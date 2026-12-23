using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026 — Fiyat ve Satış Takvimi onay özeti (RoomCalendarBulkService.PreviewAsync): kayıtla aynı doğrulama, bugünkü veriden
// eski → yeni değerler ve etkilenen oda/gün sayıları; hiçbir şey yazmaz. Kapatma sayıları kaydın gerçek sonucuyla aynıdır.
// EF InMemory (otel ayrımı ve HTTP yolu PostgreSQL testinde: TenantHttpIsolationAcceptanceTests.BulkPricePreview...).
public sealed class RoomCalendarBulkPreviewTests
{
    private static DateTime D(int days) => DateTime.Today.AddDays(days);

    [Fact]
    public async Task PricePreview_ShowsOldRangeAndNewPrice_AndWritesNothing()
    {
        await using var db = Db();
        // Oda 1 (baz 8.000): 12–13. geceler sezonlu 9.500; oda 2 (baz 6.000) sezonsuz.
        db.RoomPricings.Add(new RoomPricing { RoomId = 1, StartDate = D(12), EndDate = D(13), Price = 9500, SeasonName = "Bayram" });
        await db.SaveChangesAsync();
        var before = Digest(db);

        var preview = await Service(db).PreviewAsync([
            new() { RoomIds = [1, 2], Action = BulkCalendarAction.SetPrice, StartDate = D(10), EndDate = D(14), Price = 7000 }], replaceSeasons: true);

        Assert.True(preview.Success, string.Join(" ", preview.Errors));
        Assert.Equal((2, 5, "2 oda · 5 gün"), (preview.RoomCount, preview.DayCount, preview.Headline));
        var line = Assert.Single(preview.Lines);
        Assert.Equal((6000m, 9500m, 7000m), (line.OldPriceMin, line.OldPriceMax, line.NewPrice));
        Assert.Equal((10, 10, 2), (line.Nights, line.Changes, line.SeasonNights));
        Assert.Equal("Fiyat: 6.000–9.500 ₺ → 7.000 ₺", line.Summary);
        Assert.Contains("2 gecede kayıtlı sezon fiyatının yerini alacak.", line.Notes);
        Assert.StartsWith("A, B · ", line.Title);
        Assert.Equal(before, Digest(db));
    }

    [Fact]
    public async Task PricePreview_SingleOldPrice_IsWrittenOnce()
    {
        await using var db = Db();
        var preview = await Service(db).PreviewAsync([
            new() { RoomId = 2, Action = BulkCalendarAction.SetPrice, StartDate = D(3), EndDate = D(3), Price = 6000.5m }]);
        var line = Assert.Single(preview.Lines);
        Assert.Equal("Fiyat: 6.000 ₺ → 6.000,5 ₺", line.Summary);
        Assert.Equal((1, 1), (preview.RoomCount, preview.DayCount));
    }

    [Fact]
    public async Task ClosePreview_CountsMatchTheRealSave()
    {
        await using var db = Db();
        db.Reservations.Add(new Reservation { RoomId = 2, GuestName = "x", CheckInDate = D(8), CheckOutDate = D(9), Status = ReservationStatus.Confirmed });
        db.BlockedDates.Add(new BlockedDate { RoomId = 2, StartDate = D(10), EndDate = D(12), Source = "Booking", ExternalId = "ical-1" });
        await db.SaveChangesAsync();
        var row = new BulkCalendarRowDto { RoomId = 2, Action = BulkCalendarAction.Close, StartDate = D(-1), EndDate = D(11) };
        var before = Digest(db);

        var preview = await Service(db).PreviewAsync([row]);
        Assert.Equal(before, Digest(db));
        var line = Assert.Single(preview.Lines);
        // 13 gün: 1 geçmiş, 1 rezervasyonlu, 2 zaten kapalı (Booking) → 9 gün kapanacak.
        Assert.Equal((9, 1, 2, 1), (line.Changes, line.SkippedReserved, line.SkippedAlreadyClosed, line.SkippedPast));
        Assert.Equal("9 gün satışa kapanacak", line.Summary);
        Assert.Contains("Atlanacak: 1 rezervasyonlu, 2 zaten kapalı, 1 geçmiş gün.", line.Notes);
        Assert.Equal(13, preview.DayCount);

        var saved = await Service(db).ApplyAsync([row]);
        Assert.Equal((line.Changes, line.SkippedReserved, line.SkippedAlreadyClosed, line.SkippedPast),
            (saved.NightsClosed, saved.SkippedReserved, saved.SkippedAlreadyClosed, saved.SkippedPast));
    }

    [Fact]
    public async Task OpenPreview_CountsOnlyManualClosures_AndNamesChannelClosuresThatStay()
    {
        await using var db = Db();
        db.BlockedDates.Add(new BlockedDate { RoomId = 3, StartDate = D(4), EndDate = D(7), Source = "Manual", ExternalId = "m" });
        db.BlockedDates.Add(new BlockedDate { RoomId = 3, StartDate = D(8), EndDate = D(9), Source = "Airbnb", ExternalId = "a" });
        await db.SaveChangesAsync();
        var row = new BulkCalendarRowDto { RoomIds = [1, 3], Action = BulkCalendarAction.Open, StartDate = D(5), EndDate = D(8) };

        var preview = await Service(db).PreviewAsync([row]);
        var line = Assert.Single(preview.Lines);
        Assert.Equal((2, 1), (line.Changes, line.StaysClosed));
        Assert.Equal("2 odada toplam 2 gün satışa açılacak", line.Summary);
        Assert.Contains("1 gün Booking/Airbnb takviminden kapalı; bu günler açılmaz.", line.Notes);
        Assert.Equal(2, db.BlockedDates.Count());

        var saved = await Service(db).ApplyAsync([row]);
        Assert.Equal(line.Changes, saved.ClosuresRemoved);
    }

    [Fact]
    public async Task RulePreview_ShowsCurrentAndNewValues()
    {
        await using var db = Db();
        db.StayRestrictions.Add(new StayRestriction { RoomId = 1, StartDate = D(2), EndDate = D(3), MinNights = 2 });
        db.StayDayClosures.Add(new StayDayClosure { RoomId = 1, Date = D(2), ClosedToArrival = true });
        await db.SaveChangesAsync();
        var before = Digest(db);

        var preview = await Service(db).PreviewAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(1), EndDate = D(4), MinNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.ArrivalDeparture, StartDate = D(1), EndDate = D(7), ClosedToArrival = true, ClosedToDeparture = true,
                Weekdays = [D(2).DayOfWeek, D(5).DayOfWeek] },
            new() { RoomId = 1, Action = BulkCalendarAction.StopSell, StartDate = D(1), EndDate = D(2), StopSell = false }]);

        Assert.True(preview.Success, string.Join(" ", preview.Errors));
        Assert.Equal("En az gece: kural yok, 2 gece → 3 gece", preview.Lines[0].Summary);
        Assert.Equal((4, 4), (preview.Lines[0].Nights, preview.Lines[0].Changes));
        Assert.Equal("2 günde giriş ve çıkış kapalı olacak", preview.Lines[1].Summary);
        Assert.Contains("Şu an 1 günde giriş/çıkış kapanışı var.", preview.Lines[1].Notes);
        Assert.Equal("2 günde satış durdurması kalkacak", preview.Lines[2].Summary);
        Assert.Equal(0, preview.Lines[2].Changes);
        Assert.Equal((1, 5), (preview.RoomCount, preview.DayCount));   // D1–D5
        Assert.Equal(before, Digest(db));
    }

    [Fact]
    public async Task InvalidRows_ReturnTheSaveErrors_AndSeasonConflictAsksForOverwrite()
    {
        await using var db = Db();
        db.RoomPricings.Add(new RoomPricing { RoomId = 1, StartDate = D(10), EndDate = D(12), Price = 9000, SeasonName = "Yaz" });
        await db.SaveChangesAsync();
        var service = Service(db);

        BulkCalendarRowDto[] reversed = [new() { RoomId = 2, Action = BulkCalendarAction.Close, StartDate = D(9), EndDate = D(8) }];
        var preview = await service.PreviewAsync(reversed);
        Assert.False(preview.Success);
        Assert.Equal((await service.ApplyAsync(reversed)).Errors, preview.Errors);
        Assert.Contains("Satır 1: bitiş tarihi başlangıçtan önce olamaz.", preview.Errors);
        Assert.False(preview.NeedsReplaceSeasons);

        var foreign = await service.PreviewAsync([new() { RoomIds = [4, 99], Action = BulkCalendarAction.SetPrice, StartDate = D(1), EndDate = D(1), Price = 1 }]);
        Assert.False(foreign.Success);
        Assert.Empty(foreign.Lines);

        BulkCalendarRowDto[] overlap = [new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(12), EndDate = D(14), Price = 9500 }];
        var conflict = await service.PreviewAsync(overlap);
        Assert.False(conflict.Success);
        Assert.True(conflict.NeedsReplaceSeasons);
        Assert.Contains(conflict.Errors, e => e.Contains("Mevcut değerlerin üzerine yaz"));
        var replace = await service.PreviewAsync(overlap, replaceSeasons: true);
        Assert.True(replace.Success);
        Assert.Equal((9000m, 8000m), (replace.Lines[0].OldPriceMax, replace.Lines[0].OldPriceMin));
        Assert.Single(db.RoomPricings);
    }

    [Theory]
    [InlineData(0, 0, "23 Kasım")]
    [InlineData(0, 7, "23–30 Kasım")]
    [InlineData(5, 15, "28 Kasım – 8 Aralık")]
    public void RangeText_IsShortAndPlain(int fromOffset, int toOffset, string expected)
    {
        var today = new DateTime(2026, 11, 14);
        var start = new DateTime(2026, 11, 23).AddDays(fromOffset);
        Assert.Equal(expected, BulkCalendarText.Range(start, new DateTime(2026, 11, 23).AddDays(toOffset), today));
        Assert.Equal("23 Kasım 2027", BulkCalendarText.Range(new DateTime(2027, 11, 23), new DateTime(2027, 11, 23), today));
        Assert.Equal("4 oda", BulkCalendarText.Rooms(["A", "B", "C", "D"]));
    }

    private static string Digest(ApplicationDbContext db) => JsonSerializer.Serialize(new
    {
        prices = db.RoomPricings.AsNoTracking().OrderBy(p => p.Id).Select(p => new { p.Id, p.RoomId, p.StartDate, p.EndDate, p.Price, p.SeasonName }).ToList(),
        blocks = db.BlockedDates.AsNoTracking().OrderBy(b => b.Id).Select(b => new { b.Id, b.RoomId, b.StartDate, b.EndDate, b.Source }).ToList(),
        rules = db.StayRestrictions.AsNoTracking().OrderBy(r => r.Id).Select(r => new { r.Id, r.RoomId, r.StartDate, r.EndDate, r.MinNights, r.MaxNights }).ToList(),
        days = db.StayDayClosures.AsNoTracking().OrderBy(c => c.Id).Select(c => new { c.Id, c.RoomId, c.Date, c.ClosedToArrival, c.ClosedToDeparture, c.StopSell }).ToList()
    });

    private static RoomCalendarBulkService Service(ApplicationDbContext db) =>
        new(db, new TenantAvailabilityCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext())));

    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("bulk-preview-" + Guid.NewGuid())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options,
            SingleTenantCompatibility.CreateContext());
        db.Rooms.AddRange(
            new Room { Id = 1, RoomCode = "101", Name = "A", Capacity = 4, BaseGuestCount = 2, BasePrice = 8000, IsActive = true },
            new Room { Id = 2, RoomCode = "102", Name = "B", Capacity = 4, BaseGuestCount = 2, BasePrice = 6000, IsActive = true },
            new Room { Id = 3, RoomCode = "103", Name = "C", Capacity = 4, BaseGuestCount = 2, BasePrice = 6000, IsActive = true },
            new Room { Id = 4, RoomCode = "104", Name = "D", Capacity = 4, BaseGuestCount = 2, BasePrice = 6000, IsActive = false });
        db.SaveChanges();
        return db;
    }
}
