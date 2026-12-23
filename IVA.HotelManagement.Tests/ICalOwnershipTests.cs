using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private const string Owner = ICalSyncService.AirbnbImportOwner;
    private static readonly DateTime Start = DateTime.Today.AddDays(30);

    [Fact]
    public async Task RepeatedUidIsIdempotentAcrossFeedAndFreshScopeButIndependentAcrossRoomsAndTenants()
    {
        var options = MemoryOptions();
        var ids = new List<int>();
        foreach (var tenant in new[] { A, B })
        {
            await using var f = await Fixture.Create(options, tenant);
            f.Http.Body = Calendar(Event("shared"), Event("shared"));
            f.Settings.Values["ical_airbnb_102"] = "https://feeds.example.test/102";
            var result = await f.Sync();
            Assert.Equal(2, result.CompletedFeeds);
            Assert.Empty(result.Warnings);
            var rows = await f.Db.Reservations.ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => { Assert.Equal(tenant, r.TenantId); Assert.Equal(Owner, r.ImportOwner); Assert.Equal("shared", r.ExternalId); });
            Assert.Equal(rows.Select(r => r.Id).Order(), f.Notifications.Calls.Select(c => c.Id).Order());
            Assert.All(f.Notifications.Calls, c => Assert.False(c.Cancelled));
            ids.AddRange(rows.Select(r => r.Id));
            await using var again = await Fixture.Create(options, tenant);
            again.Http.Body = Calendar(Event("shared"));
            again.Settings.Values["ical_airbnb_102"] = "https://feeds.example.test/102";
            await again.Sync();
            Assert.Equal(2, await again.Db.Reservations.CountAsync());
            Assert.Empty(again.Notifications.Calls);
        }
        Assert.Equal(4, ids.Distinct().Count());
    }

    [Fact]
    public async Task MissingUidCancelsOnlyOwnedRowsInCurrentRoomRegardlessOfSource()
    {
        var options = MemoryOptions();
        await using var foreignTenant = await Fixture.Create(options, B);
        var otherTenant = foreignTenant.Add("missing", Owner);
        await foreignTenant.Db.SaveChangesAsync();
        await using var f = await Fixture.Create(options, A);
        var owned = f.Add("missing", Owner, ReservationSources.Direct);
        var otherRoom = f.Add("missing", Owner, room: f.Rooms[1]);
        var channex = f.Add("channex:foreign", null);
        var browser = f.Add("browser", "browser:airbnb");
        var manual = f.Add("manual", null, ReservationSources.Direct);
        await f.Db.SaveChangesAsync();
        f.Http.Body = Calendar(Event("incoming"));
        Assert.Single((await f.Sync()).Warnings);
        Assert.Equal(ReservationStatus.Cancelled, owned.Status);
        Assert.All(new[] { otherRoom, channex, browser, manual, otherTenant }, r => Assert.Equal(ReservationStatus.Confirmed, r.Status));
        Assert.Contains((owned.Id, true), f.Notifications.Calls);
        Assert.Single(f.Notifications.Calls);
        Assert.False((await f.Db.ICalSyncIssues.SingleAsync(i => i.ExternalId == "incoming")).IsResolved);
        await foreignTenant.Db.Entry(otherTenant).ReloadAsync();
        Assert.Equal(ReservationStatus.Confirmed, otherTenant.Status);
    }

    [Theory]
    [InlineData(ReservationStatus.Pending)]
    [InlineData(ReservationStatus.Confirmed)]
    [InlineData(ReservationStatus.CheckedIn)]
    [InlineData(ReservationStatus.CheckedOut)]
    public async Task LegacyBlocksWholeRoomBeforeHttpAndReviewIncludesStaysAlreadyStarted(ReservationStatus status)
    {
        await using var f = await Fixture.Create();
        var legacy = f.Add("legacy", null);
        legacy.CheckInDate = DateTime.Today.AddDays(-2);
        legacy.CheckOutDate = DateTime.Today.AddDays(2);
        legacy.Status = status;
        var owned = f.Add("owned", Owner);
        var block = f.AddBlock();
        await f.Db.SaveChangesAsync();
        var result = await f.Sync();
        Assert.Equal(0, result.CompletedFeeds);
        Assert.Single(result.Warnings);
        Assert.Empty(f.Http.Requests);
        Assert.Equal(2, await f.Db.Reservations.CountAsync());
        Assert.Equal(ReservationStatus.Confirmed, owned.Status);
        Assert.Equal(block.Id, (await f.Db.BlockedDates.SingleAsync()).Id);
        Assert.Empty(f.Notifications.Calls);
        var review = Assert.Single(await ICalSyncService.GetOwnershipReviewAsync(f.Db));
        Assert.Equal((legacy.Id, legacy.RoomId, "101"), (review.ReservationId, review.RoomId, review.RoomCode));
    }

    [Theory]
    [InlineData(null, ReservationSources.Airbnb, ReservationStatus.Cancelled, false)]
    [InlineData(null, ReservationSources.Airbnb, ReservationStatus.Confirmed, true)]
    [InlineData(null, ReservationSources.Direct, ReservationStatus.Confirmed, false)]
    [InlineData("browser:airbnb", ReservationSources.Airbnb, ReservationStatus.Confirmed, false)]
    public async Task ForeignUidCollisionRejectsWholeFeedEvenForCancelledPastOrDifferentSource(string? owner, string source, ReservationStatus status, bool past)
    {
        await using var f = await Fixture.Create();
        var foreign = f.Add("collision", owner, source);
        foreign.Status = status;
        if (past) { foreign.CheckInDate = DateTime.Today.AddDays(-4); foreign.CheckOutDate = DateTime.Today.AddDays(-2); }
        f.Add("owned", Owner);
        f.AddBlock();
        await f.Db.SaveChangesAsync();
        Assert.Empty(await ICalSyncService.GetOwnershipReviewAsync(f.Db));
        f.Http.Body = Calendar(Event("new-first"), Event("collision"), Event("new-block", "Not available"));
        await AssertRejectedUnchanged(f);
        Assert.Single(f.Http.Requests);
    }

    [Fact]
    public async Task CancelledLegacyAndChannexDoNotBlockCleanUidAndReviewIsLiveTenantScopedIncludingInactiveRooms()
    {
        var options = MemoryOptions();
        await using var other = await Fixture.Create(options, B);
        other.Add("legacy-b", null);
        await other.Db.SaveChangesAsync();
        await using var f = await Fixture.Create(options, A);
        f.Add("old-cancelled", null).Status = ReservationStatus.Cancelled;
        var channex = f.Add("channex:external", null);
        var inactive = f.Add("legacy-inactive", null, room: f.Rooms[1]);
        f.Rooms[1].IsActive = false;
        await f.Db.SaveChangesAsync();
        Assert.Equal(inactive.Id, Assert.Single(await ICalSyncService.GetOwnershipReviewAsync(f.Db)).ReservationId);
        f.Http.Body = Calendar(Event("clean"));
        Assert.Single((await f.Sync()).Warnings);
        Assert.Equal(ReservationStatus.Confirmed, channex.Status);
        Assert.False((await f.Db.ICalSyncIssues.SingleAsync(i => i.ExternalId == "clean")).IsResolved);
        inactive.Status = ReservationStatus.Cancelled;
        await f.Db.SaveChangesAsync();
        Assert.Empty(await ICalSyncService.GetOwnershipReviewAsync(f.Db));
    }

    public static IEnumerable<object[]> InvalidFeeds()
    {
        foreach (var uidLine in new[] { "", "UID:\r\n", "UID: \t\r\n", "UID:" + new string('x', 501) + "\r\n", "UID:a\r\nUID:b\r\n", "BEGIN:VALARM\r\nUID:alarm-only\r\nEND:VALARM\r\n" })
            yield return new object[] { Calendar(Event("valid-first"), RawEvent(uidLine, "Not available")) };
        foreach (var dates in new[] { "", $"DTSTART;VALUE=DATE:{Start:yyyyMMdd}\r\n", $"DTSTART;VALUE=DATE:{Start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{Start:yyyyMMdd}\r\n", $"DTSTART;VALUE=DATE:{Start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{Start.AddDays(-1):yyyyMMdd}\r\n" })
            yield return new object[] { Calendar(Event("valid-first"), "BEGIN:VEVENT\r\nUID:bad-date\r\n" + dates + "SUMMARY:Reserved\r\nEND:VEVENT\r\n") };
        yield return new object[] { "" };
        yield return new object[] { "<html>error</html>" };
        yield return new object[] { "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:broken\r\n" };
    }

    [Theory]
    [MemberData(nameof(InvalidFeeds))]
    public async Task InvalidFeedRejectsAllWritesIncludingEarlierValidEventAndExistingBlocks(string feed)
    {
        await using var f = await Fixture.Create();
        f.Add("owned-existing", Owner);
        f.AddBlock();
        await f.Db.SaveChangesAsync();
        f.Http.Body = feed;
        await AssertRejectedUnchanged(f);
    }

    [Theory]
    [InlineData("UID:folded-\r\n value\r\n", "folded-value")]
    [InlineData("UID;X-TEST=ok:parameter-value\r\n", "parameter-value")]
    public async Task FoldedAndParameterizedUidsKeepStableIdentity(string uidLine, string expected)
    {
        await using var f = await Fixture.Create();
        f.Http.Body = Calendar(RawEvent(uidLine));
        Assert.Empty((await f.Sync()).Warnings);
        Assert.Equal(expected, (await f.Db.Reservations.SingleAsync()).ExternalId);
    }

    [Fact]
    public async Task ZeroReservedAndHttpFailureNeverCancelOwnedReservations()
    {
        await using var f = await Fixture.Create();
        var owned = f.Add("owned", Owner);
        await f.Db.SaveChangesAsync();
        f.Http.Body = Calendar(Event("block", "Not available"));
        Assert.Single((await f.Sync()).Warnings);
        Assert.Equal(ReservationStatus.Confirmed, owned.Status);
        Assert.Empty(await f.Db.BlockedDates.ToListAsync());
        Assert.False((await f.Db.ICalSyncIssues.SingleAsync(i => i.ExternalId == "block")).IsResolved);
        f.Http.Status = HttpStatusCode.ServiceUnavailable;
        await AssertRejectedUnchanged(f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManualSyncReportsPartialAndAllSkippedWithoutSuccessOnly(bool cleanRoom)
    {
        await using var f = await Fixture.Create();
        f.Add("legacy", null);
        await f.Db.SaveChangesAsync();
        if (cleanRoom) f.Settings.Values["ical_airbnb_102"] = "https://feeds.example.test/102";
        f.Settings.Values["ical_hotels_101"] = "https://feeds.example.test/unsupported";
        var controller = new CalendarController(null!, null!, null!, null!, null!, null!, f.Db)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.TempData = new TempDataDictionary(controller.HttpContext, new TempStore());
        await controller.SyncIcal(f.Services);
        Assert.False(controller.TempData.ContainsKey("SuccessMessage"));
        var warning = Assert.IsType<string>(controller.TempData["WarningMessage"]);
        Assert.Contains($"Tamamlanan bağlantı: {(cleanRoom ? 1 : 0)}", warning);
        Assert.Contains("Hotels.com", warning);
        Assert.Equal(cleanRoom ? 1 : 0, f.Http.Requests.Count);
    }

    [Fact]
    public async Task NoConfiguredFeedsReportsZeroAndBookingCreatesOnlyBlocks()
    {
        await using var f = await Fixture.Create();
        f.Settings.Values.Remove("ical_airbnb_101");
        Assert.Equal(0, (await f.Sync()).CompletedFeeds);
        Assert.Empty(f.Http.Requests);
        f.Settings.Values["ical_booking_101"] = "https://feeds.example.test/booking";
        Assert.Equal(1, (await f.Sync()).CompletedFeeds);
        Assert.Empty(await f.Db.Reservations.ToListAsync());
        Assert.Equal("Booking", (await f.Db.BlockedDates.SingleAsync()).Source);
    }

    [Fact]
    public async Task OwnedRoomMoveIsRejectedBeforeAnyEditSameRoomPreservesOwnerAndManualMoveWorks()
    {
        await using var f = await Fixture.Create();
        await CheckRoomMove(f);
    }

    private static async Task CheckRoomMove(Fixture f)
    {
        var owned = f.Add("owned", Owner);
        await f.Db.SaveChangesAsync();
        var rooms = new RoomRepository(f.Db);
        var cache = f.Services.GetRequiredService<TenantMemoryCache>();
        var service = new ReservationService(new ReservationRepository(f.Db), rooms,
            new RoomPricingService(new RoomPricingRepository(f.Db), rooms), f.Services.GetRequiredService<IBlockedDateService>(),
            new Translator(), new ExtraServiceService(f.Db), cache, f.Db);
        var edit = (await service.GetForEditAsync(owned.Id))!;
        var before = Snapshot(owned);
        edit.RoomId = f.Rooms[1].Id;
        edit.GuestName = "Changed";
        edit.IsAdminOverride = true;
        var result = await service.UpdateReservationAsync(edit);
        Assert.False(result.Success);
        Assert.Contains("iCal", result.Error);
        await f.Db.Entry(owned).ReloadAsync();
        Assert.Equal(before, Snapshot(owned));
        edit.RoomId = owned.RoomId;
        Assert.True((await service.UpdateReservationAsync(edit)).Success);
        await f.Db.Entry(owned).ReloadAsync();
        Assert.Equal(Owner, owned.ImportOwner);
        Assert.Equal("owned", owned.ExternalId);
        Assert.Equal("Changed", owned.GuestName);
        var manual = f.Add(null, null, ReservationSources.Direct);
        manual.CheckInDate = Start.AddDays(10);
        manual.CheckOutDate = Start.AddDays(12);
        await f.Db.SaveChangesAsync();
        var move = (await service.GetForEditAsync(manual.Id))!;
        move.RoomId = f.Rooms[1].Id;
        Assert.True((await service.UpdateReservationAsync(move)).Success);
        await f.Db.Entry(manual).ReloadAsync();
        Assert.Equal(f.Rooms[1].Id, manual.RoomId);
        Assert.Null(manual.ImportOwner);
        Assert.Null(typeof(ReservationCreateDto).GetProperty("ImportOwner"));
        Assert.Null(typeof(ReservationEditDto).GetProperty("ImportOwner"));
    }

    private static string Snapshot(Reservation r) => JsonSerializer.Serialize(new { r.Id, r.TenantId, r.RoomId, r.ImportOwner, r.ExternalId, r.Status, r.GuestName, r.CheckInDate, r.CheckOutDate, r.Source, r.Notes });
    private static async Task AssertRejectedUnchanged(Fixture f)
    {
        var before = (await f.Db.Reservations.AsNoTracking().OrderBy(r => r.Id).ToListAsync()).Select(Snapshot).ToArray();
        var blocks = await f.Db.BlockedDates.OrderBy(b => b.Id).Select(b => new { b.Id, b.ExternalId, b.StartDate, b.EndDate }).ToListAsync();
        var result = await f.Sync();
        Assert.Equal(0, result.CompletedFeeds);
        Assert.NotEmpty(result.Warnings);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(before, (await f.Db.Reservations.OrderBy(r => r.Id).ToListAsync()).Select(Snapshot).ToArray());
        Assert.Equal(blocks, await f.Db.BlockedDates.OrderBy(b => b.Id).Select(b => new { b.Id, b.ExternalId, b.StartDate, b.EndDate }).ToListAsync());
        Assert.Empty(f.Notifications.Calls);
    }

    private static string Calendar(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//IVA Tests//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";
    private static string Event(string uid, string summary = "Reserved") => RawEvent($"UID:{uid}\r\n", summary);
    private static string RawEvent(string uidLine, string summary = "Reserved") => $"BEGIN:VEVENT\r\n{uidLine}DTSTART;VALUE=DATE:{Start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{Start.AddDays(2):yyyyMMdd}\r\nSUMMARY:{summary}\r\nEND:VEVENT\r\n";
    private static DbContextOptions<ApplicationDbContext> MemoryOptions() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private sealed class Fixture : IAsyncDisposable
    {
        public required ServiceProvider Services { get; init; }
        public ApplicationDbContext Db => Services.GetRequiredService<ApplicationDbContext>();
        public required Room[] Rooms { get; init; }
        public FakeHttp Http { get; } = new();
        public Settings Settings { get; } = new();
        public Notifications Notifications { get; } = new();
        public Task<ICalSyncResult> Sync() => Services.GetRequiredService<ICalSyncService>().SyncNowAsync();
        public Reservation Add(string? uid, string? owner, string source = ReservationSources.Airbnb, Room? room = null)
        {
            var row = new Reservation { RoomId = (room ?? Rooms[0]).Id, ExternalId = uid, ImportOwner = owner, Source = source,
                Status = ReservationStatus.Confirmed, CheckInDate = Start, CheckOutDate = Start.AddDays(2), GuestName = "Original", GuestCount = 1 };
            Db.Reservations.Add(row);
            return row;
        }
        public BlockedDate AddBlock()
        {
            var row = new BlockedDate { RoomId = Rooms[0].Id, Source = "Airbnb", ExternalId = "existing-block", StartDate = Start.AddDays(5), EndDate = Start.AddDays(7) };
            Db.BlockedDates.Add(row);
            return row;
        }
        public static async Task<Fixture> Create(DbContextOptions<ApplicationDbContext>? options = null, Guid? tenant = null)
        {
            var context = new TestContext(tenant ?? A);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMemoryCache();
            services.AddSingleton<ITenantContext>(context);
            services.AddSingleton(new ApplicationDbContext(options ?? MemoryOptions(), context));
            services.AddSingleton<TenantMemoryCache>();
            services.AddSingleton<TenantAvailabilityCache>();
            services.AddSingleton<IBlockedDateService, BlockedDateService>();
            Fixture f = null!;
            services.AddSingleton<ISiteSettingService>(_ => f.Settings);
            services.AddSingleton<IReservationNotificationService>(_ => f.Notifications);
            services.AddSingleton<IHttpClientFactory>(_ => f.Http);
            services.AddSingleton<ICalSyncService>();
            var provider = services.BuildServiceProvider();
            var db = provider.GetRequiredService<ApplicationDbContext>();
            var rooms = await db.Rooms.OrderBy(r => r.RoomCode).ToArrayAsync();
            if (rooms.Length == 0)
            {
                rooms = new[] { "101", "102" }.Select(code => new Room { RoomCode = code, Name = code, Capacity = 4, BasePrice = 1000 }).ToArray();
                db.Rooms.AddRange(rooms);
                await db.SaveChangesAsync();
            }
            f = new Fixture { Services = provider, Rooms = rooms };
            return f;
        }
        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        public Func<Task>? BeforeResponse { get; set; }
        public string Body { get; set; } = Calendar(Event("incoming"));
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public List<string> Requests { get; } = new();
        public HttpClient CreateClient(string name) { Assert.Equal("ICalFeeds", name); return new HttpClient(this, false); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("feeds.example.test", request.RequestUri!.Host);
            Requests.Add(request.RequestUri.ToString());
            if (BeforeResponse != null) await BeforeResponse();
            return new HttpResponseMessage(Status) { Content = new StringContent(Body) };
        }
    }
    private sealed class Settings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new() { ["module_ical_sync_enabled"] = "true", ["ical_sync_enabled"] = "true", ["ical_airbnb_101"] = "https://feeds.example.test/101" };
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(Values);
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetValueAsync(string key, string? value) { Values[key] = value; return Task.CompletedTask; }
    }
    private sealed class Notifications : IReservationNotificationService
    {
        public List<(int Id, bool Cancelled)> Calls { get; } = new();
        public Task NotifyICalReservationAsync(int id, string source, bool isCancelled) { Assert.True(id > 0); Calls.Add((id, isCancelled)); return Task.CompletedTask; }
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string name, DateTime start, DateTime end, string url) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int count, bool breakfast, int id, bool autoConfirmed = false) => Task.CompletedTask;
    }
    private sealed class TempStore : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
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
}
