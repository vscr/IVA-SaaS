using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantSeedingTests
{
    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Fact]
    public async Task SeedTenantDefaultsIsPerTenantAndIdempotent()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = new TestTenant(Guid.NewGuid());
        var b = new TestTenant(Guid.NewGuid());
        await using var dbA = new ApplicationDbContext(options, a);
        await using var dbB = new ApplicationDbContext(options, b);

        await DbSeeder.SeedTenantDefaultsAsync(dbA);

        // A is seeded; B (same database, different tenant) sees nothing of A's — its own defaults are absent.
        Assert.True(await dbA.SiteSettings.AnyAsync());
        Assert.False(await dbB.SiteSettings.AnyAsync());

        // Idempotent: re-seeding A does not duplicate its settings.
        var countA = await dbA.SiteSettings.CountAsync();
        await DbSeeder.SeedTenantDefaultsAsync(dbA);
        Assert.Equal(countA, await dbA.SiteSettings.CountAsync());

        // B can be seeded independently.
        await DbSeeder.SeedTenantDefaultsAsync(dbB);
        Assert.True(await dbB.SiteSettings.AnyAsync());
    }
}
