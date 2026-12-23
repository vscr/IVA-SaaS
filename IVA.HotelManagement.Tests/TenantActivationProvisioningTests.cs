using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantActivationProvisioningTests
{
    private sealed class RejectTranslation : SaveChangesInterceptor
    {
        public bool Enabled = true;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Enabled && data.Context!.ChangeTracker.Entries<Translation>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Synthetic provisioning failure");
            return ValueTask.FromResult(result);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FailedDefaultsDoNotExposeDraftHostAndRetryCompletesAllTranslationsOnce()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var failure = new RejectTranslation();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(
            $"Host=localhost;Database={database};Username=postgres;Password=postgres").AddInterceptors(failure));
        services.AddScoped<TenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<TenantAccessService>();
        services.AddScoped<TenantProvisioningService>();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        try
        {
            await db.Database.MigrateAsync();
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            var tenant = await catalog.CreateAsync("synthetic", "Synthetic");
            var owner = new ApplicationUser { UserName = "owner@example.test", NormalizedUserName = "OWNER@EXAMPLE.TEST", Email = "owner@example.test", NormalizedEmail = "OWNER@EXAMPLE.TEST", FullName = "Synthetic Owner" };
            db.Users.Add(owner);
            await db.SaveChangesAsync();
            await catalog.AddMembershipAsync(tenant.Id, owner.Email, TenantRole.Owner);
            var domain = await catalog.AddDomainAsync(tenant.Id, "synthetic.localhost");
            await catalog.VerifyDomainAsync(tenant.Id, domain.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetActiveAsync(tenant.Id, true));
            db.ChangeTracker.Clear();
            Assert.False((await db.Tenants.SingleAsync()).IsActive);
            Assert.Null(await catalog.ResolveHostAsync(domain.Host));
            Assert.Empty(await db.SiteSettings.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await db.Translations.IgnoreQueryFilters().ToListAsync());

            failure.Enabled = false;
            await catalog.SetActiveAsync(tenant.Id, true);
            Assert.NotNull(await catalog.ResolveHostAsync(domain.Host));
            Assert.Equal(3, await db.Translations.IgnoreQueryFilters().CountAsync(t => t.Key == "payment.summary_kind_custom"));
            var total = await db.Translations.IgnoreQueryFilters().CountAsync();
            await catalog.SetActiveAsync(tenant.Id, true);
            Assert.Equal(total, await db.Translations.IgnoreQueryFilters().CountAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
