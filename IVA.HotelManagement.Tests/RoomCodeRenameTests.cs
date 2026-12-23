using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class RoomCodeRenameTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static RoomService Service(ApplicationDbContext db) => new(new RoomRepository(db), db, null!);
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenant) => new(options, new Context(tenant));
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("a b")] [InlineData("a/b")]
    [InlineData("oda-ı")] [InlineData("12345678901")] [InlineData("enabled_1")]
    public async Task InvalidCodesNeverChangeRoomOrCreateAlias(string? code)
    {
        await using var db = Db(Memory(), A);
        var room = await Seed(db);
        var result = await Service(db).RenameRoomCodeAsync(room.Id, code);
        Assert.False(result.Success);
        Assert.Equal("101", room.RoomCode);
        Assert.Empty(await db.SiteSettings.ToListAsync());
        Assert.False((await Service(db).CreateRoomAsync(Form(code!))).Success);
    }

    [Fact]
    public async Task AliasesReserveCodesAndCannotBeRemovedOrResolvedAcrossHotels()
    {
        var options = Memory();
        await using var db = Db(options, A);
        var room = await Seed(db);
        var second = new Room { RoomCode = "102", Name = "Second", BasePrice = 100 };
        db.Rooms.Add(second); await db.SaveChangesAsync();
        Assert.True((await Service(db).RenameRoomCodeAsync(room.Id, " Suite-1 ")).Success);
        Assert.False((await Service(db).CreateRoomAsync(Form(" 101 "))).Success);
        Assert.False((await Service(db).CreateRoomAsync(Form("suite-1"))).Success);
        Assert.False((await Service(db).RenameRoomCodeAsync(second.Id, "101")).Success);
        Assert.False((await Service(db).RemoveRoomCodeAliasAsync(second.Id, "101")).Success);
        Assert.False((await Service(db).RenameRoomCodeAsync(room.Id, "SUITE-1")).Success);
        Assert.False((await Service(db).RenameRoomCodeAsync(room.Id, "303", "101")).Success);

        await using var other = Db(options, B);
        Assert.Empty(await Service(other).GetRoomCodeAliasesAsync(room.Id));
        Assert.False((await Service(other).RemoveRoomCodeAliasAsync(room.Id, "101")).Success);
        Assert.False((await Service(other).RenameRoomCodeAsync(room.Id, "303")).Success);
        Assert.Empty(await Calendar(other).GenerateICalAsync("101"));
        // Even a malformed cross-hotel alias cannot cross the room query filter.
        other.SiteSettings.Add(new SiteSetting { Key = RoomCodeRules.AliasKey("forged"), Value = room.Id.ToString() });
        await other.SaveChangesAsync();
        Assert.Empty(await Calendar(other).GenerateICalAsync("forged"));
        Assert.True((await Service(other).CreateRoomAsync(Form("101"))).Success);

        Assert.True((await Service(db).RemoveRoomCodeAliasAsync(room.Id, "101")).Success);
        Assert.Empty(await Calendar(db).GenerateICalAsync("101"));
        Assert.True((await Service(db).CreateRoomAsync(Form("101"))).Success);
        room.IsActive = false; await db.SaveChangesAsync();
        Assert.Empty(await Calendar(db).GenerateICalAsync("Suite-1"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlRenameMovesAllSettingsKeepsOpaqueIdsAndSupportsRenameBack() => WithDatabase(async (options, db) =>
    {
        var room = await Seed(db);
        var other = new Room { RoomCode = "102", Name = "Unchanged", BasePrice = 100 };
        db.Rooms.Add(other); await db.SaveChangesAsync();
        var reservation = new Reservation { RoomId = room.Id, GuestName = "Synthetic", GuestCount = 1,
            CheckInDate = DateTime.Today.AddDays(3), CheckOutDate = DateTime.Today.AddDays(5),
            Status = ReservationStatus.Confirmed, ImportOwner = "ical:airbnb", ExternalId = "Airbnb_101_opaque", TotalPrice = 100 };
        var block = new BlockedDate { RoomId = room.Id, Source = "Manual", ExternalId = "Booking_101_opaque",
            StartDate = DateTime.Today.AddDays(7), EndDate = DateTime.Today.AddDays(8) };
        db.Reservations.Add(reservation); db.BlockedDates.Add(block);
        db.RoomPricings.Add(new RoomPricing { RoomId = room.Id, StartDate = DateTime.Today, EndDate = DateTime.Today.AddDays(30), Price = 123 });
        foreach (var key in RoomCodeRules.IcalKeys("101"))
            db.SiteSettings.Add(new SiteSetting { Key = key, Value = key.Contains("enabled") ? "false" : "https://feeds.example.test/" + key, Description = "Synthetic" });
        db.SiteSettings.AddRange(new SiteSetting { Key = "ical_booking_102", Value = "other-room" },
            new SiteSetting { Key = "ical_booking_Suite-1", Value = "stale-target" });
        await db.SaveChangesAsync();
        var original = await Calendar(db).GenerateICalAsync("101");
        var first = await Service(db).RenameRoomCodeAsync(room.Id, " Suite-1 ", "101");
        Assert.True(first.Success, first.Error); Assert.Equal(6, first.MovedSettings);
        db.ChangeTracker.Clear();
        var renamed = await db.Rooms.SingleAsync(r => r.Id == room.Id);
        Assert.Equal("Suite-1", renamed.RoomCode);
        Assert.Equal(new[] { "101" }, await Service(db).GetRoomCodeAliasesAsync(room.Id));
        Assert.Equal(Events(original), Events(await Calendar(db).GenerateICalAsync("101")));
        Assert.Equal(Events(original), Events(await Calendar(db).GenerateICalAsync("Suite-1")));
        Assert.Equal("Airbnb_101_opaque", (await db.Reservations.SingleAsync()).ExternalId);
        Assert.Equal("ical:airbnb", (await db.Reservations.SingleAsync()).ImportOwner);
        Assert.Equal("Booking_101_opaque", (await db.BlockedDates.SingleAsync()).ExternalId);
        Assert.Equal(123, (await db.RoomPricings.SingleAsync()).Price);
        Assert.Equal("other-room", (await db.SiteSettings.SingleAsync(s => s.Key == "ical_booking_102")).Value);
        foreach (var key in RoomCodeRules.IcalKeys("101")) Assert.False(await db.SiteSettings.AnyAsync(s => s.Key == key));
        Assert.Equal(6, await db.SiteSettings.CountAsync(s => s.Key.EndsWith("_Suite-1")));
        Assert.True((await Service(db).RenameRoomCodeAsync(room.Id, "101", "Suite-1")).Success);
        Assert.Equal(new[] { "Suite-1" }, await Service(db).GetRoomCodeAliasesAsync(room.Id));
        Assert.Equal(Events(original), Events(await Calendar(db).GenerateICalAsync("Suite-1")));
        Assert.True((await Service(db).RemoveRoomCodeAliasAsync(room.Id, "Suite-1")).Success);
        Assert.Empty(await Calendar(db).GenerateICalAsync("Suite-1"));
        await using var b = Db(options, B);
        Assert.True((await Service(b).CreateRoomAsync(Form("101"))).Success);
        Assert.Empty(await b.SiteSettings.ToListAsync());
    });

    [Fact]
    public async Task StaleDestinationSettingsAreRemovedWhenSourceIsAbsent()
    {
        await using var db = Db(Memory(), A);
        var room = await Seed(db);
        db.SiteSettings.Add(new SiteSetting { Key = "ical_booking_202", Value = "stale-feed" });
        await db.SaveChangesAsync();
        Assert.True((await Service(db).RenameRoomCodeAsync(room.Id, "202")).Success);
        Assert.False(await db.SiteSettings.AnyAsync(s => s.Key == "ical_booking_202"));
    }

    [Fact]
    public async Task CachedPublicMonthShowsNewCodeAndInactiveAliasesNeverExport()
    {
        await using var db = Db(Memory(), A);
        var room = await Seed(db); var calendar = Calendar(db); var date = DateTime.Today;
        Assert.Equal("101", (await calendar.GetPublicRoomCalendarAsync(room.Id, date.Year, date.Month)).RoomCode);
        Assert.True((await Service(db).RenameRoomCodeAsync(room.Id, "202")).Success);
        Assert.Equal("202", (await calendar.GetPublicRoomCalendarAsync(room.Id, date.Year, date.Month)).RoomCode);
        room.IsActive = false; await db.SaveChangesAsync();
        Assert.Empty(await calendar.GenerateICalAsync("101"));
        Assert.Empty(await calendar.GenerateICalAsync("202"));
        Assert.Empty((await calendar.GetPublicRoomCalendarAsync(room.Id, date.Year, date.Month)).RoomCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlSaveFailureRollsBackRenameAndSettingMoves() => WithDatabase(async (options, db) =>
    {
        var room = await Seed(db);
        db.SiteSettings.Add(new SiteSetting { Key = "ical_airbnb_101", Value = "original" });
        await db.SaveChangesAsync();
        var interceptor = new FailSave();
        var intercepted = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(db.Database.GetConnectionString())
            .AddInterceptors(interceptor).Options;
        await using var writer = Db(intercepted, A);
        interceptor.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(writer).RenameRoomCodeAsync(room.Id, "202"));
        await writer.SaveChangesAsync(); // Failure must not leave pending changes that a later Save could persist.
        db.ChangeTracker.Clear();
        Assert.Equal("101", (await db.Rooms.SingleAsync()).RoomCode);
        Assert.Equal("original", (await db.SiteSettings.SingleAsync()).Value);
        Assert.True((await Service(writer).RenameRoomCodeAsync(room.Id, "202")).Success);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlCreateRenameAndSettingsShareTenantGate() => WithDatabase(async (options, db) =>
    {
        var room = await Seed(db);
        await using var writer = Db(options, A);
        await using (var gate = await new RoomRepository(db).AcquireChannexMutationLockAsync())
        {
            await Assert.ThrowsAsync<ChannexStagingException>(() => Service(writer).RenameRoomCodeAsync(room.Id, "202"));
            await Assert.ThrowsAsync<ChannexStagingException>(() => Service(writer).CreateRoomAsync(Form("202")));
            await Assert.ThrowsAsync<ChannexStagingException>(() => Service(writer).UpdateIcalSettingsAsync(Urls("101")));
            await Assert.ThrowsAsync<ChannexStagingException>(() => Service(writer).RemoveRoomCodeAliasAsync(room.Id, "old"));
            await using var b = Db(options, B);
            Assert.True((await Service(b).CreateRoomAsync(Form("202"))).Success);
        }
        Assert.True((await Service(writer).RenameRoomCodeAsync(room.Id, "202")).Success);
        Assert.False((await Service(writer).CreateRoomAsync(Form("101"))).Success);
        Assert.False((await Service(writer).CreateRoomAsync(Form("202"))).Success);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlStaleIcalFormIsRejectedWithoutChangingCurrentSettings() => WithDatabase(async (options, db) =>
    {
        var room = await Seed(db);
        var old = Urls("101"); old["ical_airbnb_enabled_101"] = "true,false";
        Assert.True((await Service(db).UpdateIcalSettingsAsync(old)).Success);
        Assert.True((await Service(db).RenameRoomCodeAsync(room.Id, "202")).Success);
        var before = await db.SiteSettings.AsNoTracking().OrderBy(s => s.Key).Select(s => new { s.Key, s.Value }).ToListAsync();
        Assert.False((await Service(db).UpdateIcalSettingsAsync(old)).Success);
        var malicious = Urls("202"); malicious["ical_sync_enabled"] = "false";
        Assert.False((await Service(db).UpdateIcalSettingsAsync(malicious)).Success);
        var oversize = Urls("202"); oversize["ical_airbnb_202"] = new string('a', 1001);
        Assert.False((await Service(db).UpdateIcalSettingsAsync(oversize)).Success);
        Assert.Equal(before, await db.SiteSettings.AsNoTracking().OrderBy(s => s.Key).Select(s => new { s.Key, s.Value }).ToListAsync());
        var current = Urls("202"); current["ical_booking_enabled_202"] = "true";
        Assert.True((await Service(db).UpdateIcalSettingsAsync(current)).Success);
        Assert.Equal("false", (await db.SiteSettings.SingleAsync(s => s.Key == "ical_airbnb_enabled_202")).Value);
        Assert.Equal("true", (await db.SiteSettings.SingleAsync(s => s.Key == "ical_booking_enabled_202")).Value);
    });

    private static Dictionary<string, string> Urls(string code) => RoomCodeRules.Platforms.ToDictionary(p => $"ical_{p}_{code}", p => "https://feeds.example.test/" + p);
    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlAlreadyTrackedRoomCannotOverwriteACompletedRename() => WithDatabase(async (options, db) =>
    {
        var room = await Seed(db); // This context retains the old tracked room.
        await using (var concurrent = Db(options, A))
            Assert.True((await Service(concurrent).RenameRoomCodeAsync(room.Id, "202", "101")).Success);
        Assert.False((await Service(db).RenameRoomCodeAsync(room.Id, "303", "101")).Success);
        Assert.Equal("202", (await db.Rooms.SingleAsync()).RoomCode);
        Assert.Equal(new[] { "101" }, await Service(db).GetRoomCodeAliasesAsync(room.Id));
        Assert.False(await db.SiteSettings.AnyAsync(s => s.Key == RoomCodeRules.AliasKey("202")));
    });

    private static RoomListDto Form(string code) => new() { RoomCode = code, Name = "Synthetic", BasePrice = 100, IsActive = true };
    private static async Task<Room> Seed(ApplicationDbContext db)
    {
        var room = new Room { RoomCode = "101", Name = "Synthetic", BasePrice = 100, IsActive = true };
        db.Rooms.Add(room); await db.SaveChangesAsync(); return room;
    }
    private static CalendarService Calendar(ApplicationDbContext db) => new(db, new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId)));
    private static string[] Events(string ical) => ical.Split('\n').Select(s => s.Trim())
        .Where(s => s.StartsWith("UID:") || s.StartsWith("DTSTART") || s.StartsWith("DTEND")).ToArray();
    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = Db(options, A);
        try
        {
            await db.Database.MigrateAsync();
            db.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "A" }, new Tenant { Id = B, Slug = "b", Name = "B" });
            await db.SaveChangesAsync(); await test(options, db);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await db.Database.EnsureDeletedAsync();
        }
    }
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    private sealed class FailSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Fail) { Fail = false; throw new InvalidOperationException("Synthetic save failure"); }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
}
