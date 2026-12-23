using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class HeritageRoomDetailsPostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoomDetailsRoundTripWithinTenantOnly()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var tenantA = SingleTenantCompatibility.TenantId;
        var tenantB = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;

        await using var setup = Context(options, tenantA);
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(
                new Tenant { Id = tenantA, Slug = "heritage-a", Name = "Hotel A", IsActive = true },
                new Tenant { Id = tenantB, Slug = "heritage-b", Name = "Hotel B", IsActive = true });
            await setup.SaveChangesAsync();

            var first = new Room { RoomCode = "101", Name = "A Room", Capacity = 2, BasePrice = 1000,
                AreaSqm = 24, BedLayout = "Çift kişilik yatak", ViewDescription = "Vadi", PriceIncludesBreakfast = true };
            setup.Rooms.Add(first);
            await setup.SaveChangesAsync();

            await using var other = Context(options, tenantB);
            other.Rooms.Add(new Room { RoomCode = "101", Name = "B Room", Capacity = 2, BasePrice = 1000,
                AreaSqm = 32, PriceIncludesBreakfast = false });
            await other.SaveChangesAsync();

            setup.ChangeTracker.Clear();
            var a = await setup.Rooms.SingleAsync();
            var b = await other.Rooms.SingleAsync();
            Assert.Equal(24, a.AreaSqm);
            Assert.Equal("Çift kişilik yatak", a.BedLayout);
            Assert.Equal("Vadi", a.ViewDescription);
            Assert.True(a.PriceIncludesBreakfast);
            Assert.Equal(32, b.AreaSqm);
            Assert.Null(b.BedLayout);
            Assert.False(b.PriceIncludesBreakfast);
            Assert.NotEqual(a.Id, b.Id);
            Assert.Null(await other.Rooms.FindAsync(a.Id));

            var serviceA = new RoomService(new RoomRepository(setup), setup, null!);
            var serviceB = new RoomService(new RoomRepository(other), other, null!);
            var listA = Assert.Single(await serviceA.GetAllActiveRoomsAsync());
            var listB = Assert.Single(await serviceB.GetAllActiveRoomsAsync());
            var detailA = await serviceA.GetRoomDetailAsync(a.Id);
            Assert.Equal(24, listA.AreaSqm);
            Assert.Equal("Vadi", listA.ViewDescription);
            Assert.True(listA.PriceIncludesBreakfast);
            Assert.Equal(32, listB.AreaSqm);
            Assert.Equal("Çift kişilik yatak", detailA!.BedLayout);
            Assert.Null(await serviceB.GetRoomDetailAsync(a.Id));
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid test database target.");
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext Context(DbContextOptions<ApplicationDbContext> options, Guid id) =>
        new(options, new TestContext(id));

    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
