using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexStayRestrictionPostgreSqlTests
{
    private static readonly Guid TenantA = SingleTenantCompatibility.TenantId;
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MigrationEnforcesTenantRoomTypeAndValueBoundaries()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(
                new Tenant { Id = TenantA, Slug = "restrictions-a", Name = "Restrictions A", IsActive = true },
                new Tenant { Id = TenantB, Slug = "restrictions-b", Name = "Restrictions B", IsActive = true });
            await platform.SaveChangesAsync();

            var typeA = await SeedRoomTypeAsync(options, TenantA, "A");
            var typeB = await SeedRoomTypeAsync(options, TenantB, "B");
            var from = new DateOnly(2026, 11, 1);
            await using (var a = Db(options, TenantA))
            {
                a.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeA,
                    StartDate = from, EndDate = from.AddDays(2), MinStayArrival = 3,
                    ClosedToArrival = true, ClosedToDeparture = false });
                await a.SaveChangesAsync();
            }
            await using (var b = Db(options, TenantB))
            {
                Assert.Empty(await b.ChannelStayRestrictions.ToListAsync());
                Assert.Null(await b.ChannelStayRestrictions.FirstOrDefaultAsync(r => r.ChannelRoomTypeId == typeA));
                b.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeB,
                    StartDate = from, EndDate = from, MinStayArrival = 2, ClosedToDeparture = true });
                await b.SaveChangesAsync();
            }
            await using (var a = Db(options, TenantA))
            {
                var owned = Assert.Single(await a.ChannelStayRestrictions.ToListAsync());
                Assert.Equal(typeA, owned.ChannelRoomTypeId);
                Assert.Equal(3, owned.MinStayArrival);
                Assert.True(owned.ClosedToArrival);
                Assert.False(owned.ClosedToDeparture);
                a.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeB,
                    StartDate = from, EndDate = from, MinStayArrival = 2 });
                await Assert.ThrowsAsync<DbUpdateException>(() => a.SaveChangesAsync());
            }
            await using (var invalidDate = Db(options, TenantA))
            {
                invalidDate.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeA,
                    StartDate = from.AddDays(1), EndDate = from, MinStayArrival = 2 });
                await Assert.ThrowsAsync<DbUpdateException>(() => invalidDate.SaveChangesAsync());
            }
            await using (var invalidStay = Db(options, TenantA))
            {
                invalidStay.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeA,
                    StartDate = from, EndDate = from, MinStayArrival = 0 });
                await Assert.ThrowsAsync<DbUpdateException>(() => invalidStay.SaveChangesAsync());
            }
            await using (var verify = Db(options, TenantA))
                Assert.Single(await verify.ChannelStayRestrictions.ToListAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<int> SeedRoomTypeAsync(DbContextOptions<ApplicationDbContext> options, Guid tenant, string suffix)
    {
        await using var db = Db(options, tenant);
        var connection = new ChannelConnection { ProviderCode = "channex", DisplayName = "Restriction " + suffix,
            ApiBaseUrl = "https://staging.channex.io/api/v1/" };
        db.ChannelConnections.Add(connection);
        await db.SaveChangesAsync();
        var property = new ChannelPropertyMapping { ChannelConnectionId = connection.Id,
            LocalPropertyKey = "hotel", ExternalPropertyId = Guid.NewGuid().ToString(), PropertyName = "Hotel " + suffix };
        db.ChannelPropertyMappings.Add(property);
        await db.SaveChangesAsync();
        var type = new ChannelRoomType { ChannelPropertyMappingId = property.Id,
            Code = "standard", Title = "Standard " + suffix };
        db.ChannelRoomTypes.Add(type);
        await db.SaveChangesAsync();
        return type.Id;
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenant) => new(options, new TestContext(tenant));

    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }
}
