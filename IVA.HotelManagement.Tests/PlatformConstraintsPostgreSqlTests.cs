using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Database-level enforcement of the one-domain / one-Owner rules — independent of the service checks —
// so two concurrent writers on separate connections cannot both create a second domain or Owner.
public sealed class PlatformConstraintsPostgreSqlTests
{
    private static DbContextOptions<ApplicationDbContext> Options(string database) =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task DatabaseRejectsSecondDomainAndSecondOwnerPerTenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = Options(database);
        var tenantId = Guid.NewGuid();
        await using var db = new ApplicationDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            db.Tenants.Add(new Tenant { Id = tenantId, Slug = "hotel-a", Name = "Hotel A" });
            db.Users.AddRange(
                new ApplicationUser { Id = "u1", UserName = "u1", Email = "u1@x.com" },
                new ApplicationUser { Id = "u2", UserName = "u2", Email = "u2@x.com" });
            db.TenantDomains.Add(new TenantDomain { TenantId = tenantId, Host = "a.example.com", IsPrimary = true });
            db.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = "u1", Role = TenantRole.Owner, IsActive = true });
            await db.SaveChangesAsync();

            // A second domain for the same tenant (different host) — from a separate connection — is refused.
            await using (var other = new ApplicationDbContext(options))
            {
                other.TenantDomains.Add(new TenantDomain { TenantId = tenantId, Host = "b.example.com", IsPrimary = false });
                await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
            }

            // A second Owner (different user) for the same tenant is refused by the partial unique index;
            // a non-Owner membership for the same user is still allowed.
            await using (var other = new ApplicationDbContext(options))
            {
                other.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = "u2", Role = TenantRole.Owner, IsActive = true });
                await Assert.ThrowsAsync<DbUpdateException>(() => other.SaveChangesAsync());
            }
            await using (var other = new ApplicationDbContext(options))
            {
                other.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = "u2", Role = TenantRole.Staff, IsActive = true });
                await other.SaveChangesAsync(); // Staff is fine
            }

            Assert.Equal(1, await db.TenantDomains.CountAsync(d => d.TenantId == tenantId));
            Assert.Equal(1, await db.TenantMemberships.CountAsync(m => m.TenantId == tenantId && m.Role == TenantRole.Owner));
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
