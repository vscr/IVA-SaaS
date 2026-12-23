using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// A3: the availability re-check and the write run under a tenant+room PostgreSQL advisory lock, so concurrent
// writers on separate connections (website, group, agency, admin move, reactivation, Channex) can never double-book.
public sealed class RoomAllocationConcurrencyPostgreSqlTests
{
    private const string Unavailable = "Seçilen tarihler için bu oda müsait değildir.";
    private const string AgencyUnavailable = "Seçilen tarihler için bu oda müsait değil.";
    private const string ReactivationRefused = "Bu tarihlerde oda başka bir rezervasyonla dolu; iptal edilen rezervasyon yeniden etkinleştirilemez.";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private const string PropertyId = "11111111-1111-1111-1111-111111111111";
    private const string RemoteRoomTypeId = "22222222-2222-2222-2222-222222222222";

    [TenantDataIsolationTests.LocalSqlFact]
    public Task TenParallelWebsiteBookingsForOneRoomProduceExactlyOne() => WithDatabaseAsync(async options =>
    {
        var roomId = await SeedRoomsAsync(options, 1).ContinueWith(t => t.Result[0]);
        var checkIn = DateTime.Today.AddDays(20);

        // Overlapping, not identical, stays: every pair conflicts on at least one night.
        var results = await RunParallelAsync(Enumerable.Range(0, 10).Select(i => (Func<ApplicationDbContext, Task<(bool Success, string? Error)>>)(async db =>
        {
            var r = await Website(db).CreateReservationAsync(Dto(roomId, checkIn.AddDays(i % 2), 2, $"Guest {i}"));
            return (r.Success, r.Error);
        })), options);

        Assert.Single(results, r => r.Success);
        Assert.All(results.Where(r => !r.Success), r => Assert.Equal(Unavailable, r.Error));
        await using var verify = Db(options);
        Assert.Equal(1, await verify.Reservations.CountAsync(r => r.RoomId == roomId && r.Status != ReservationStatus.Cancelled));
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task CrossOrderedGroupsNeverDeadlockOrPartiallyBook() => WithDatabaseAsync(async options =>
    {
        var rooms = await SeedRoomsAsync(options, 2);
        var (a, b) = (rooms[0], rooms[1]);
        for (var round = 0; round < 5; round++)
        {
            var checkIn = DateTime.Today.AddDays(30 + round * 5);
            var results = await RunParallelAsync(new Func<ApplicationDbContext, Task<(bool Success, string? Error)>>[]
            {
                async db => { var r = await Website(db).CreateGroupReservationAsync([Dto(a, checkIn, 2, "AB"), Dto(b, checkIn, 2, "AB")]); return (r.Success, r.Error); },
                async db => { var r = await Website(db).CreateGroupReservationAsync([Dto(b, checkIn, 2, "BA"), Dto(a, checkIn, 2, "BA")]); return (r.Success, r.Error); }
            }, options);

            Assert.Single(results, r => r.Success);
            Assert.Equal(Unavailable, results.Single(r => !r.Success).Error);
            await using var verify = Db(options);
            var booked = await verify.Reservations.Where(r => r.CheckInDate == checkIn).ToListAsync();
            Assert.Equal(2, booked.Count); // the winner's two rooms, nothing of the loser
            Assert.Single(booked.Select(r => r.GuestName).Distinct());
            Assert.Single(booked.Select(r => r.GuestAccessToken).Distinct()); // one group token
            Assert.Equal(new[] { a, b }.Order(), booked.Select(r => r.RoomId).Order());
        }
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task WebsiteAgencyAndAdminMoveRaceForTheLastRoomHaveOneWinner() => WithDatabaseAsync(async options =>
    {
        var roomId = (await SeedRoomsAsync(options, 1))[0];
        var window = DateTime.Today.AddDays(60);
        int agencyId, movableId, cancelledId;
        await using (var setup = Db(options))
        {
            var agency = new Agency { Name = "Test Acenta" };
            var movable = Existing(roomId, DateTime.Today.AddDays(90), ReservationStatus.Confirmed, "Movable");
            var cancelled = Existing(roomId, window, ReservationStatus.Cancelled, "Cancelled");
            setup.AddRange(agency, movable, cancelled);
            await setup.SaveChangesAsync();
            (agencyId, movableId, cancelledId) = (agency.Id, movable.Id, cancelled.Id);
        }

        var results = await RunParallelAsync(new Func<ApplicationDbContext, Task<(bool Success, string? Error)>>[]
        {
            async db => { var r = await Website(db).CreateReservationAsync(Dto(roomId, window, 2, "Web")); return (r.Success, r.Error); },
            async db =>
            {
                var r = await new AgencyService(db, new BlockedDateService(db, Cache())).CreateReservationAsync(agencyId,
                    new AgencyReservationCreateDto { RoomId = roomId, CheckInDate = window, CheckOutDate = window.AddDays(2), GuestName = "Agency", GuestCount = 2 }, null, null);
                return (r.Success, r.Error);
            },
            async db =>
            {
                var service = Website(db);
                var edit = (await service.GetForEditAsync(movableId))!;
                edit.CheckInDate = window; edit.CheckOutDate = window.AddDays(2);
                return await service.UpdateReservationAsync(edit);
            }
        }, options);

        Assert.Single(results, r => r.Success);
        Assert.All(results.Where(r => !r.Success), r => Assert.Contains(r.Error, new[] { Unavailable, AgencyUnavailable }));
        await using (var verify = Db(options))
            Assert.Equal(1, await verify.Reservations.CountAsync(r => r.RoomId == roomId && r.Status != ReservationStatus.Cancelled
                && r.CheckInDate < window.AddDays(2) && r.CheckOutDate > window));

        // Reactivating a cancelled booking on now-occupied nights is refused like a new booking.
        await using (var db = Db(options))
        {
            var reactivated = await Website(db).UpdateStatusAsync(cancelledId, ReservationStatus.Confirmed);
            Assert.False(reactivated.Success);
            Assert.Equal(ReactivationRefused, reactivated.Error);
        }
        await using (var verify = Db(options))
            Assert.Equal(ReservationStatus.Cancelled, (await verify.Reservations.SingleAsync(r => r.Id == cancelledId)).Status);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task OtaBookingIsNeverDroppedInEitherOrderAgainstADirectBooking() => WithDatabaseAsync(async options =>
    {
        var roomId = (await SeedRoomsAsync(options, 1))[0];
        int connectionId;
        await using (var setup = Db(options))
        {
            var tenant = await setup.Tenants.SingleAsync(t => t.Id == setup.CurrentTenantId);
            tenant.AllowedModulesJson = "[\"channel_channex\"]";
            tenant.ChannexWebhookEnabled = true;
            tenant.ChannexWebhookPropertyId = PropertyId;
            var connection = new ChannelConnection
            {
                ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test",
                    RoomTypes = [new ChannelRoomType { Code = "101", Title = "101", ExternalRoomTypeId = RemoteRoomTypeId, ExternalRatePlanId = "rate",
                        RatePlanDisplayName = "IVA STANDARD 101", IsActive = true, Members = [new ChannelRoomTypeMember { RoomId = roomId, IsActive = true }] }] }]
            };
            setup.ChannelConnections.Add(connection);
            await setup.SaveChangesAsync();
            connectionId = connection.Id;
        }

        // Order 1: direct first, then OTA -> OTA stored as overbooking with an operator issue.
        var first = DateTime.Today.AddDays(100);
        await using (var db = Db(options))
            Assert.True((await Website(db).CreateReservationAsync(Dto(roomId, first, 2, "Direct 1"))).Success);
        await ReceiveAsync(options, connectionId, first, 1);
        await using (var verify = Db(options))
        {
            var ota = await verify.Reservations.SingleAsync(r => r.ExternalId != null && r.ExternalId.StartsWith($"channex:{PropertyId}:{BookingId(1)}:"));
            Assert.Equal(ReservationStatus.Confirmed, ota.Status);
            Assert.Contains("ÇAKIŞMA", ota.Notes);
            Assert.True(await verify.ChannelSyncIssues.AnyAsync(i => i.IssueType == "overbooking" && i.ExternalReference == BookingId(1) && !i.IsResolved));
            Assert.True((await verify.ChannelBookingRevisions.SingleAsync(r => r.ExternalBookingId == BookingId(1))).ProcessedAt != null);
        }

        // Order 2: OTA first, then direct -> the direct booking is refused, no overbooking.
        var second = DateTime.Today.AddDays(110);
        await ReceiveAsync(options, connectionId, second, 2);
        await using (var db = Db(options))
        {
            var direct = await Website(db).CreateReservationAsync(Dto(roomId, second, 2, "Direct 2"));
            Assert.False(direct.Success);
            Assert.Equal(Unavailable, direct.Error);
        }
        await using (var verify = Db(options))
            Assert.False(await verify.ChannelSyncIssues.AnyAsync(i => i.IssueType == "overbooking" && i.ExternalReference == BookingId(2)));

        // Truly concurrent rounds: whichever wins, the OTA booking is saved; it is flagged only if the direct one won.
        for (var round = 3; round < 8; round++)
        {
            var checkIn = DateTime.Today.AddDays(100 + round * 10);
            var n = round;
            var results = await RunParallelAsync(new Func<ApplicationDbContext, Task<(bool Success, string? Error)>>[]
            {
                async db => { var r = await Website(db).CreateReservationAsync(Dto(roomId, checkIn, 2, $"Direct {n}")); return (r.Success, r.Error); },
                async db => { await ReceiveAsync(db, connectionId, checkIn, n); return (true, null); }
            }, options);
            await using var verify = Db(options);
            Assert.Equal(1, await verify.Reservations.CountAsync(r => r.ExternalId != null && r.ExternalId.StartsWith($"channex:{PropertyId}:{BookingId(n)}:")));
            var overbooked = await verify.ChannelSyncIssues.AnyAsync(i => i.IssueType == "overbooking" && i.ExternalReference == BookingId(n));
            Assert.Equal(results[0].Success, overbooked);
            if (!results[0].Success) Assert.Equal(Unavailable, results[0].Error);
        }
    });

    private static async Task ReceiveAsync(DbContextOptions<ApplicationDbContext> options, int connectionId, DateTime checkIn, int n)
    {
        await using var db = Db(options);
        await ReceiveAsync(db, connectionId, checkIn, n);
    }

    private static async Task ReceiveAsync(ApplicationDbContext db, int connectionId, DateTime checkIn, int n)
    {
        using var http = new HttpClient(new NoHttp());
        var service = new ChannexBookingService(db, new ChannexStagingClient(http), new EphemeralDataProtectionProvider(), Cache());
        string arrival = checkIn.ToString("yyyy-MM-dd"), departure = checkIn.AddDays(2).ToString("yyyy-MM-dd");
        var data = new ChannexBookingData($"44444444-4444-4444-8444-{n:D12}", BookingId(n), PropertyId, "new", "Booking.com", $"OTA-{n}", "TRY",
            "OTA Guest", "", "", arrival, departure, 230m, [new(RemoteRoomTypeId, "rate", arrival, departure, 230m, 2, 0)]);
        await service.ReceiveAsync(connectionId, data, new ChannexOptions { PropertyId = PropertyId, ApiKey = "test-key" }, default, acknowledge: false);
        var revision = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync(r => r.ExternalBookingId == BookingId(n));
        Assert.Null(revision.LastError); // the revision was applied, not parked as failed
    }

    private static string BookingId(int n) => $"33333333-3333-4333-8333-{n:D12}";

    // Every task gets its own DbContext (own connection); tasks are released together to maximise contention.
    private static async Task<(bool Success, string? Error)[]> RunParallelAsync(
        IEnumerable<Func<ApplicationDbContext, Task<(bool Success, string? Error)>>> work, DbContextOptions<ApplicationDbContext> options)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = work.Select(w => Task.Run(async () =>
        {
            await using var db = Db(options);
            await db.Database.OpenConnectionAsync(); // connect before the gate so the race is on the lock, not on connecting
            await gate.Task;
            return await w(db);
        })).ToArray();
        gate.SetResult();
        var all = Task.WhenAll(tasks);
        if (await Task.WhenAny(all, Task.Delay(Deadline)) != all)
            throw new TimeoutException("Concurrent writers did not finish; possible lock wait or deadlock.");
        return await all; // rethrows a PostgreSQL deadlock (40P01) or any other failure
    }

    private static async Task WithDatabaseAsync(Func<DbContextOptions<ApplicationDbContext>, Task> test)
    {
        // Always a new disposable database on the local instance; never the pilot database.
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres;Maximum Pool Size=50").Options;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.Add(new Tenant { Id = SingleTenantCompatibility.TenantId, Slug = "hotel-a", Name = "Hotel A", IsActive = true });
            await platform.SaveChangesAsync();
            await test(options);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static async Task<int[]> SeedRoomsAsync(DbContextOptions<ApplicationDbContext> options, int count)
    {
        await using var db = Db(options);
        var rooms = Enumerable.Range(1, count).Select(i => new Room { Name = $"Room {100 + i}", RoomCode = $"{100 + i}", Capacity = 4, BasePrice = 1000, IsActive = true }).ToList();
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        return rooms.Select(r => r.Id).ToArray();
    }

    private static Reservation Existing(int roomId, DateTime checkIn, ReservationStatus status, string guest) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), GuestName = guest, GuestCount = 2,
        Status = status, Currency = "TL", TotalPrice = 2000
    };

    private static ReservationCreateDto Dto(int roomId, DateTime checkIn, int nights, string guest) => new()
    {
        RoomId = roomId, CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(nights), GuestName = guest, GuestPhone = "5550000000",
        GuestEmail = "guest@example.com", GuestCount = 2
    };

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options) => new(options, SingleTenantCompatibility.CreateContext());
    private static TenantMemoryCache Cache() => new(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext());

    private static ReservationService Website(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        var cache = Cache();
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), new Translator(), new ExtraServiceService(db), cache, db);
    }

    private sealed class Translator : ITranslator
    {
        public string this[string key] => key;
        public string Lang => "tr";
        public bool IsRtl => false;
        public string NativeName => "Türkçe";
        public string FlagIcon => "";
        public string Url(string path) => "/tr" + path;
    }

    private sealed class NoHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("No Channex HTTP call is expected without acknowledgement: " + request.RequestUri);
    }
}
