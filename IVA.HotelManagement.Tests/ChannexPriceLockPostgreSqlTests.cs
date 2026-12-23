using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

// The Channex sale-hold release uses ChannexDatabaseLock. Price writers must use
// that same tenant lock until their SaveChanges has completed.
public sealed class ChannexPriceLockPostgreSqlTests
{
    private static readonly Guid TenantA = SingleTenantCompatibility.TenantId;
    private static readonly Guid TenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("season-create")]
    [InlineData("season-update")]
    [InlineData("season-delete")]
    [InlineData("season-delete-bulk")]
    [InlineData("room-update")]
    [InlineData("room-create")]
    public Task SaleHoldReleaseLockRejectsPriceWritesWithoutPartialChanges(string operation) => WithDatabaseAsync(async options =>
    {
        var (roomId, priceId) = await SeedAsync(options, TenantA);
        await using var releaseDb = Db(options, TenantA);
        await using var releaseLock = new ChannexDatabaseLock(releaseDb);
        await releaseLock.AcquireAsync(default);

        await using (var writerDb = Db(options, TenantA))
            await Assert.ThrowsAsync<ChannexStagingException>(() => WriteAsync(writerDb, operation, roomId, priceId));

        await using (var verify = Db(options, TenantA))
        {
            var room = await verify.Rooms.SingleAsync(r => r.Id == roomId);
            Assert.Equal(1000m, room.BasePrice);
            Assert.Equal(2, room.BaseGuestCount);
            Assert.Equal(100m, room.ExtraGuestPrice);
            Assert.Equal(1, await verify.Rooms.CountAsync());
            var prices = await verify.RoomPricings.ToListAsync();
            Assert.Single(prices);
            Assert.Equal(priceId, prices[0].Id);
            Assert.Equal(1200m, prices[0].Price);
        }

        await releaseLock.DisposeAsync();
        await using (var retryDb = Db(options, TenantA))
            await WriteAsync(retryDb, operation, roomId, priceId);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task AnotherTenantCanEditPricesWhileSaleHoldReleaseLockIsHeld() => WithDatabaseAsync(async options =>
    {
        var (roomA, _) = await SeedAsync(options, TenantA);
        var (roomB, _) = await SeedAsync(options, TenantB);
        await using var releaseDb = Db(options, TenantA);
        await using var releaseLock = new ChannexDatabaseLock(releaseDb);
        await releaseLock.AcquireAsync(default);

        await using (var writerB = Db(options, TenantB))
            await WriteAsync(writerB, "room-update", roomB, 0);

        await using var verifyA = Db(options, TenantA);
        await using var verifyB = Db(options, TenantB);
        Assert.Equal(1000m, (await verifyA.Rooms.SingleAsync(r => r.Id == roomA)).BasePrice);
        Assert.Equal(1500m, (await verifyB.Rooms.SingleAsync(r => r.Id == roomB)).BasePrice);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task ChannexSaleHoldReleaseCannotEnterWhilePriceSaveIsInProgress() => WithDatabaseAsync(async options =>
    {
        var (roomId, _) = await SeedAsync(options, TenantA);
        var pause = new PausePriceSave();
        var writerOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(ConnectionString(options))
            .AddInterceptors(pause).Options;

        await using var writerDb = Db(writerOptions, TenantA);
        var write = WriteAsync(writerDb, "room-update", roomId, 0);
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        try
        {
            await using var releaseDb = Db(options, TenantA);
            await using var releaseLock = new ChannexDatabaseLock(releaseDb);
            await Assert.ThrowsAsync<ChannexStagingException>(() => releaseLock.AcquireAsync(default));
        }
        finally { pause.Continue.TrySetResult(); }
        await write.WaitAsync(TimeSpan.FromSeconds(20));
        await using var verify = Db(options, TenantA);
        Assert.Equal(1500m, (await verify.Rooms.SingleAsync(r => r.Id == roomId)).BasePrice);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task FailedPriceSaveReleasesLockAndLeavesStoredPriceUnchanged() => WithDatabaseAsync(async options =>
    {
        var (roomId, _) = await SeedAsync(options, TenantA);
        var failingOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(ConnectionString(options)).AddInterceptors(new RejectPriceSave()).Options;
        await using (var writer = Db(failingOptions, TenantA))
            await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(writer, "room-update", roomId, 0));

        await using var releaseDb = Db(options, TenantA);
        await using var releaseLock = new ChannexDatabaseLock(releaseDb);
        await releaseLock.AcquireAsync(default);
        await using var verify = Db(options, TenantA);
        Assert.Equal(1000m, (await verify.Rooms.SingleAsync(r => r.Id == roomId)).BasePrice);
    });

    private static async Task WriteAsync(ApplicationDbContext db, string operation, int roomId, int priceId)
    {
        var rooms = new RoomRepository(db);
        var pricing = new RoomPricingService(new RoomPricingRepository(db), rooms);
        var roomService = new RoomService(rooms, db, pricing);
        var start = DateTime.Today.AddDays(30);
        var dto = new RoomPricingDto { Id = priceId, RoomId = roomId, StartDate = start,
            EndDate = start.AddDays(10), Price = 1500m, SeasonName = "Changed" };
        switch (operation)
        {
            case "season-create":
                dto.Id = null;
                dto.StartDate = start.AddDays(20);
                dto.EndDate = dto.StartDate.AddDays(10);
                Assert.True((await pricing.CreateAsync(dto)).Success);
                break;
            case "season-update": Assert.True((await pricing.UpdateAsync(dto)).Success); break;
            case "season-delete": Assert.True((await pricing.DeleteAsync(priceId)).Success); break;
            case "season-delete-bulk": Assert.True((await pricing.DeleteBulkAsync([priceId])).Success); break;
            case "room-update":
                Assert.True((await roomService.UpdateRoomAsync(new RoomListDto { Id = roomId, RoomCode = "101",
                    Name = "Room", Capacity = 4, IsActive = true, BasePrice = 1500m,
                    BaseGuestCount = 3, ExtraGuestPrice = 175m })).Success);
                break;
            case "room-create":
                Assert.True((await roomService.CreateRoomAsync(new RoomListDto { RoomCode = "102",
                    Name = "New room", Capacity = 2, IsActive = true, BasePrice = 1500m,
                    BaseGuestCount = 2, ExtraGuestPrice = 175m })).Success);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(operation));
        }
    }

    private static async Task<(int RoomId, int PriceId)> SeedAsync(DbContextOptions<ApplicationDbContext> options, Guid tenant)
    {
        await using var db = Db(options, tenant);
        var room = new Room { Name = "Room", RoomCode = "101", Capacity = 4, IsActive = true,
            BasePrice = 1000m, BaseGuestCount = 2, ExtraGuestPrice = 100m };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var start = DateTime.Today.AddDays(30);
        var price = new RoomPricing { RoomId = room.Id, StartDate = start, EndDate = start.AddDays(10),
            Price = 1200m, SeasonName = "Original" };
        db.RoomPricings.Add(price);
        await db.SaveChangesAsync();
        return (room.Id, price.Id);
    }

    private static async Task WithDatabaseAsync(Func<DbContextOptions<ApplicationDbContext>, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var connection = $"Host=localhost;Database={database};Username=postgres;Password=postgres;Maximum Pool Size=30";
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connection).Options;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(
                new Tenant { Id = TenantA, Slug = "price-lock-a", Name = "Hotel A", IsActive = true },
                new Tenant { Id = TenantB, Slug = "price-lock-b", Name = "Hotel B", IsActive = true });
            await platform.SaveChangesAsync();
            await test(options);
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static string ConnectionString(DbContextOptions<ApplicationDbContext> options)
    {
        using var db = new ApplicationDbContext(options);
        return db.Database.GetConnectionString()!;
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenant) =>
        new(options, new TestTenant(tenant));

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class PausePriceSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Continue.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class RejectPriceSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated price save failure");
    }
}
