using System.Linq.Expressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public static class TenantDataModel
{
    public static void Configure(ModelBuilder model, ApplicationDbContext context)
    {
        var ownedTypes = model.Model.GetEntityTypes().Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType)).ToArray();
        foreach (var type in ownedTypes)
        {
            var builder = model.Entity(type.ClrType);
            builder.Property<Guid>("TenantId").IsRequired().ValueGeneratedNever().IsConcurrencyToken();
            var parameter = Expression.Parameter(type.ClrType, "entity");
            var current = Expression.Property(Expression.Constant(context), nameof(context.CurrentTenantId));
            builder.HasQueryFilter(Expression.Lambda(Expression.AndAlso(
                Expression.NotEqual(current, Expression.Constant(Guid.Empty)),
                Expression.Equal(Expression.Property(parameter, "TenantId"), current)), parameter));

            // All hotel-local unique values (room code, settings key, phone, etc.) belong to a tenant.
            foreach (var index in type.GetIndexes().Where(i => i.IsUnique && i.Properties.All(p => p.Name != "TenantId")).ToArray())
            {
                var names = new[] { "TenantId" }.Concat(index.Properties.Select(p => p.Name)).ToArray();
                var filter = index.GetFilter();
                type.RemoveIndex(index);
                builder.HasIndex(names).IsUnique().HasFilter(filter);
            }
        }
        model.Entity<SiteSetting>().HasKey(s => new { s.TenantId, s.Key });

        // Preserve navigations while making every hotel-to-hotel FK include the same TenantId.
        foreach (var type in ownedTypes)
        foreach (var foreignKey in type.GetForeignKeys().Where(f => typeof(ITenantOwned).IsAssignableFrom(f.PrincipalEntityType.ClrType)).ToArray())
        {
            var principal = foreignKey.PrincipalEntityType;
            var principalNames = new[] { "TenantId" }.Concat(foreignKey.PrincipalKey.Properties.Select(p => p.Name)).Distinct().ToArray();
            var key = model.Entity(principal.ClrType).HasAlternateKey(principalNames).Metadata;
            var properties = new[] { type.FindProperty("TenantId")! }.Concat(foreignKey.Properties).Distinct().ToArray();
            foreignKey.SetProperties(properties, key);
            // SQL SET NULL would also null the required TenantId. Explicit unlinking is required instead.
            if (foreignKey.DeleteBehavior == DeleteBehavior.SetNull) foreignKey.DeleteBehavior = DeleteBehavior.Restrict;
        }
        foreach (var type in ownedTypes)
            model.Entity(type.ClrType).HasOne(typeof(Tenant), null).WithMany().HasForeignKey("TenantId").OnDelete(DeleteBehavior.Restrict);
    }

    public static void ValidateWrites(ApplicationDbContext db)
    {
        var entries = db.ChangeTracker.Entries<ITenantOwned>()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray();
        if (entries.Length == 0) return; // Global catalog/Identity operations need no hotel scope.
        var tenantId = db.CurrentTenantId;
        if (tenantId == Guid.Empty) throw new InvalidOperationException("Tenant bağlamı olmadan otel verisi yazılamaz.");
        foreach (var entry in entries)
        {
            var tenant = entry.Property(e => e.TenantId);
            if (tenant.CurrentValue != Guid.Empty && tenant.CurrentValue != tenantId
                || entry.State != EntityState.Added && tenant.OriginalValue != Guid.Empty && tenant.OriginalValue != tenantId)
                throw new InvalidOperationException("Başka bir otele ait kayıt değiştirilemez.");
            tenant.CurrentValue = tenantId;
            if (entry.State != EntityState.Added)
            {
                // Also protects detached updates/deletes: SQL WHERE includes this concurrency token.
                tenant.OriginalValue = tenantId;
                tenant.IsModified = false;
            }
        }
    }
}
