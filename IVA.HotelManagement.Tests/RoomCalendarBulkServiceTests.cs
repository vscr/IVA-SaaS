using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Heritage T3d — Fiyatlandırma toplu formu (sezon fiyatı / satışa kapat / aç / en az gece / giriş-çıkış) ve bitiş günü dahil sezon
// çakışması. Heritage testleri birebir + hedef ekleri. EF InMemory: gerçek transaction değildir (kilitler atlanır); tenant ve tek
// transaction davranışı PostgreSQL testinde.
public sealed class RoomCalendarBulkServiceTests
{
    private static DateTime D(int days) => DateTime.Today.AddDays(days);

    [Fact]
    public async Task InvalidRow_SavesNothing_AndReportsDisplayedLineNumbers()
    {
        await using var db = Db();
        var result = await Service(db).ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(5), Price = 9000 },
            new() { RoomId = 2, Action = BulkCalendarAction.SetPrice, StartDate = D(9), EndDate = D(8), Price = 9000 },
            new(),                                                                                  // boş satır yok sayılır
            new() { RoomId = 3, Action = BulkCalendarAction.Close, StartDate = D(-3), EndDate = D(-2) }]);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.StartsWith("Satır 2:"));
        Assert.Contains(result.Errors, e => e.StartsWith("Satır 4:"));
        Assert.DoesNotContain(result.Errors, e => e.StartsWith("Satır 1:") || e.StartsWith("Satır 3:"));
        Assert.Empty(db.RoomPricings);   // geçerli satır da kaydedilmedi
        Assert.Empty(db.BlockedDates);
    }

    [Fact]
    public async Task SeasonPrices_AllowSingleNight_ButRejectInclusiveOverlap()
    {
        await using var db = Db();
        db.RoomPricings.Add(new RoomPricing { RoomId = 1, StartDate = D(10), EndDate = D(12), Price = 9000 });
        await db.SaveChangesAsync();
        var service = Service(db);

        var sharedDay = await service.ApplyAsync([new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(12), EndDate = D(14), Price = 9500 }]);
        Assert.False(sharedDay.Success); // 12. gece hem kayıtlı hem yeni sezonda olurdu

        var batchOverlap = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(20), EndDate = D(21), Price = 9500 },
            new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(21), EndDate = D(22), Price = 9700 }]);
        Assert.False(batchOverlap.Success);
        Assert.Contains(batchOverlap.Errors, e => e.StartsWith("Satır 1 ve 2:"));

        var singleNight = await service.ApplyAsync([new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(13), EndDate = D(13), Price = 9800, SeasonName = " Tek gece " }]);
        Assert.True(singleNight.Success, string.Join(" ", singleNight.Errors));
        var saved = Assert.Single(db.RoomPricings.Where(p => p.StartDate == D(13)));
        Assert.Equal(D(13), saved.EndDate);
        Assert.Equal("Tek gece", saved.SeasonName);
        Assert.Equal(2, db.RoomPricings.Count());

        var repository = new RoomPricingRepository(db);
        Assert.True(await repository.HasOverlapAsync(1, D(12), D(12)));   // bitiş günü dahil → çakışır
        Assert.False(await repository.HasOverlapAsync(1, D(14), D(15)));
    }

    [Fact]
    public async Task MixedRows_AreAppliedTogether_WithCalendarRules()
    {
        await using var db = Db();
        db.Reservations.Add(new Reservation { RoomId = 2, GuestName = "x", CheckInDate = D(8), CheckOutDate = D(9), Status = ReservationStatus.Confirmed });
        db.BlockedDates.Add(new BlockedDate { RoomId = 3, StartDate = D(9), EndDate = D(10), Source = "Manual", ExternalId = "Manual_3" });
        db.BlockedDates.Add(new BlockedDate { RoomId = 3, StartDate = D(11), EndDate = D(12), Source = "Booking", ExternalId = "ical-1" });
        await db.SaveChangesAsync();

        var result = await Service(db).ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(5), Price = 9000 },
            new() { RoomId = 2, Action = BulkCalendarAction.Close, StartDate = D(7), EndDate = D(8) },
            new() { RoomId = 3, Action = BulkCalendarAction.Open, StartDate = D(9), EndDate = D(11) }]);

        Assert.True(result.Success, string.Join(" ", result.Errors));
        Assert.Equal(1, result.PricesCreated);
        Assert.Equal(1, result.NightsClosed);     // 7. gece kapandı
        Assert.Equal(1, result.SkippedReserved);  // 8. gece rezervasyonlu → atlandı
        Assert.Equal(1, result.ClosuresRemoved);  // yalnız manuel kapatma kaldırıldı
        Assert.Single(db.RoomPricings);
        Assert.Single(db.BlockedDates.Where(b => b.RoomId == 2 && b.StartDate == D(7)));
        Assert.Single(db.BlockedDates.Where(b => b.RoomId == 3)); // iCal (Booking) kapatmasına dokunulmadı
    }

    [Fact]
    public async Task InactiveOrUnknownRoom_IsRejected()
    {
        await using var db = Db();
        var result = await Service(db).ApplyAsync([
            new() { RoomId = 4, Action = BulkCalendarAction.Close, StartDate = D(1), EndDate = D(1) },
            new() { RoomId = 99, Action = BulkCalendarAction.Close, StartDate = D(1), EndDate = D(1) }]);
        Assert.False(result.Success);
        Assert.Equal(2, result.Errors.Count(e => e.EndsWith("oda seçin.")));
        Assert.Empty(db.BlockedDates);
    }

    [Fact]
    public async Task MultiRoomRow_CreatesOneSeasonPerRoom_AndValidatesEveryRoom()
    {
        await using var db = Db();
        var service = Service(db);

        var withInactive = await service.ApplyAsync([
            new() { RoomIds = [1, 4], Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(9), Price = 9000 }]);
        Assert.False(withInactive.Success);
        Assert.Contains(withInactive.Errors, e => e == "Satır 1: oda seçin.");
        Assert.Empty(db.RoomPricings);

        var ok = await service.ApplyAsync([
            new() { RoomIds = [1, 2, 2], RoomId = 3, Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(9), Price = 9000, SeasonName = "Yaz" },
            new() { RoomIds = [2, 3], Action = BulkCalendarAction.Close, StartDate = D(20), EndDate = D(20) }]);
        Assert.True(ok.Success, string.Join(" ", ok.Errors));
        Assert.Equal(3, ok.PricesCreated);
        Assert.Equal(new[] { 1, 2, 3 }, db.RoomPricings.OrderBy(p => p.RoomId).Select(p => p.RoomId).ToArray());
        Assert.All(db.RoomPricings, p => Assert.Equal(("Yaz", 9000m, D(5), D(9)), (p.SeasonName, p.Price, p.StartDate, p.EndDate)));
        Assert.Equal(2, ok.NightsClosed);
    }

    [Fact]
    public async Task ExistingSeasonOverlap_IsRejectedWithHint_UnlessReplaceIsOn()
    {
        await using var db = Db();
        db.RoomPricings.AddRange(
            new RoomPricing { RoomId = 1, StartDate = D(10), EndDate = D(30), Price = 9000, SeasonName = "Yaz" }, // ortası değişir → bölünür
            new RoomPricing { RoomId = 2, StartDate = D(12), EndDate = D(14), Price = 7000 },                      // tamamen kapsanır → silinir
            new RoomPricing { RoomId = 2, StartDate = D(18), EndDate = D(25), Price = 7500 },                      // başı değişir → kısalır
            new RoomPricing { RoomId = 2, StartDate = D(5), EndDate = D(9), Price = 7100 });                       // dokunulmaz
        await db.SaveChangesAsync();
        var service = Service(db);
        BulkCalendarRowDto[] rows = [new() { RoomIds = [1, 2], Action = BulkCalendarAction.SetPrice, StartDate = D(12), EndDate = D(20), Price = 12000, SeasonName = "Bayram" }];

        var rejected = await service.ApplyAsync(rows);
        Assert.False(rejected.Success);
        Assert.Contains(rejected.Errors, e => e.StartsWith("Satır 1: oda 101") && e.Contains("Yaz"));
        Assert.Contains(rejected.Errors, e => e.StartsWith("Satır 1: oda 102"));
        Assert.Contains(rejected.Errors, e => e.Contains("üzerine yaz"));
        Assert.Equal(4, db.RoomPricings.Count());

        var replaced = await service.ApplyAsync(rows, replaceSeasons: true);
        Assert.True(replaced.Success, string.Join(" ", replaced.Errors));
        Assert.Equal(2, replaced.PricesCreated);
        Assert.Equal(3, replaced.SeasonsAdjusted);

        var room1 = db.RoomPricings.Where(p => p.RoomId == 1).OrderBy(p => p.StartDate).Select(p => new { p.StartDate, p.EndDate, p.Price, p.SeasonName }).ToList();
        Assert.Equal(new[] {
            new { StartDate = D(10), EndDate = D(11), Price = 9000m, SeasonName = (string?)"Yaz" },
            new { StartDate = D(12), EndDate = D(20), Price = 12000m, SeasonName = (string?)"Bayram" },
            new { StartDate = D(21), EndDate = D(30), Price = 9000m, SeasonName = (string?)"Yaz" } }, room1);
        var room2 = db.RoomPricings.Where(p => p.RoomId == 2).OrderBy(p => p.StartDate).Select(p => new { p.StartDate, p.EndDate, p.Price }).ToList();
        Assert.Equal(new[] {
            new { StartDate = D(5), EndDate = D(9), Price = 7100m },
            new { StartDate = D(12), EndDate = D(20), Price = 12000m },
            new { StartDate = D(21), EndDate = D(25), Price = 7500m } }, room2);

        // Her gece tek fiyat: kayıtlı sezonlar artık birbiriyle çakışmaz.
        var repository = new RoomPricingRepository(db);
        foreach (var p in db.RoomPricings.ToList())
            Assert.False(await repository.HasOverlapAsync(p.RoomId, p.StartDate, p.EndDate, p.Id));
    }

    [Fact]
    public async Task ReplaceMode_StillRejectsOverlapBetweenRowsOfTheSameRoom()
    {
        await using var db = Db();
        var result = await Service(db).ApplyAsync([
            new() { RoomIds = [1, 2], Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(9), Price = 9000 },
            new() { RoomIds = [2], Action = BulkCalendarAction.SetPrice, StartDate = D(9), EndDate = D(12), Price = 9500 }], replaceSeasons: true);
        Assert.False(result.Success);
        Assert.Equal("Satır 1 ve 2: oda 102 için sezon tarihleri çakışıyor.", Assert.Single(result.Errors));
        Assert.Empty(db.RoomPricings);
    }

    // ===== Hedef ekleri =====

    [Fact]
    public async Task StayRuleRows_SetAndReleaseNights_AndRejectOverlappingRowsOfTheSameRoom()
    {
        await using var db = Db();
        var service = Service(db);
        var saturday = Enumerable.Range(1, 14).Select(D).First(d => d.DayOfWeek == DayOfWeek.Saturday);

        var overlapping = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(5), EndDate = D(10), MinNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(10), EndDate = D(12), MinNights = 2 }]);
        Assert.Equal("Satır 1 ve 2: oda 101 için en az gece tarihleri çakışıyor.", Assert.Single(overlapping.Errors));

        var applied = await service.ApplyAsync([
            new() { RoomIds = [1, 2], Action = BulkCalendarAction.MinStay, StartDate = D(5), EndDate = D(20), MinNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.ArrivalDeparture, StartDate = saturday, EndDate = saturday.AddDays(13),
                ClosedToArrival = true, Weekdays = [DayOfWeek.Saturday] }]);
        Assert.True(applied.Success, string.Join(" ", applied.Errors));
        Assert.Equal((2, 2), (applied.StayRulesSet, applied.DayClosuresSet));
        Assert.All(db.StayDayClosures, c => Assert.Equal((DayOfWeek.Saturday, true, false), (c.Date.DayOfWeek, c.ClosedToArrival, c.ClosedToDeparture)));

        // Boş "en az gece" seçilen günlerde kuralı kaldırır; kalan günler korunur (ikiye bölünür).
        var released = await service.ApplyAsync([new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(10), EndDate = D(12) }]);
        Assert.True(released.Success, string.Join(" ", released.Errors));
        Assert.Equal(1, released.StayRulesRemoved);
        Assert.Equal(new[] { (D(5), D(9)), (D(13), D(20)) },
            db.StayRestrictions.Where(r => r.RoomId == 1).OrderBy(r => r.StartDate).Select(r => new { r.StartDate, r.EndDate }).ToList()
                .Select(r => (r.StartDate, r.EndDate)));

        // İki kutu da boş: seçilen günlerin kapanışı kalkar.
        var opened = await service.ApplyAsync([new() { RoomId = 1, Action = BulkCalendarAction.ArrivalDeparture, StartDate = saturday, EndDate = saturday }]);
        Assert.Equal(1, opened.DayClosuresRemoved);
        Assert.Single(db.StayDayClosures);
    }

    [Fact]
    public async Task MaxStayAndStopSellRows_PreserveOtherRules_AndReportTheirOwnCounts()
    {
        await using var db = Db();
        var service = Service(db);
        var saturday = Enumerable.Range(1, 14).Select(D).First(d => d.DayOfWeek == DayOfWeek.Saturday);

        var setup = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(5), EndDate = D(20), MinNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.ArrivalDeparture, StartDate = saturday, EndDate = saturday, ClosedToDeparture = true }]);
        Assert.True(setup.Success, string.Join(" ", setup.Errors));

        var applied = await service.ApplyAsync([
            new() { RoomIds = [1, 2], Action = BulkCalendarAction.MaxStay, StartDate = D(10), EndDate = D(25), MaxNights = 7 },
            new() { RoomId = 1, Action = BulkCalendarAction.StopSell, StartDate = saturday, EndDate = saturday.AddDays(13),
                StopSell = true, Weekdays = [DayOfWeek.Saturday] }]);
        Assert.True(applied.Success, string.Join(" ", applied.Errors));
        // Oda 101'de en çok gece en az gece sınırında ikiye bölünür: iki kural satırı + oda 102'de bir satır.
        Assert.Equal((3, 2, 0, 0), (applied.MaxStayRulesSet, applied.StopSellSet, applied.StayRulesSet, applied.DayClosuresSet));
        var rules = db.StayRestrictions.Where(r => r.RoomId == 1).ToList();
        Assert.Equal((3, (int?)7), (StayRules.MinNightsFor(rules, 1, D(15)), StayRules.MaxNightsFor(rules, 1, D(15))));
        Assert.Equal((3, (int?)null), (StayRules.MinNightsFor(rules, 1, D(6)), StayRules.MaxNightsFor(rules, 1, D(6))));
        var closure = db.StayDayClosures.Single(c => c.Date == saturday);
        Assert.Equal((false, true, true), (closure.ClosedToArrival, closure.ClosedToDeparture, closure.StopSell));
        Assert.Equal(2, db.StayDayClosures.Count(c => c.StopSell));

        // Boş "en çok gece" ve işaretsiz "satışı durdur" yalnız kendi kuralını kaldırır.
        var cleared = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(10), EndDate = D(25) },
            new() { RoomId = 1, Action = BulkCalendarAction.StopSell, StartDate = saturday, EndDate = saturday.AddDays(13) }]);
        Assert.True(cleared.Success, string.Join(" ", cleared.Errors));
        Assert.True(cleared.MaxStayRulesRemoved > 0);
        Assert.Equal(2, cleared.StopSellRemoved);
        rules = db.StayRestrictions.Where(r => r.RoomId == 1).ToList();
        Assert.Equal((3, (int?)null), (StayRules.MinNightsFor(rules, 1, D(15)), StayRules.MaxNightsFor(rules, 1, D(15))));
        Assert.Equal((false, true, false), db.StayDayClosures.Where(c => c.Date == saturday).Select(c => new { c.ClosedToArrival, c.ClosedToDeparture, c.StopSell })
            .AsEnumerable().Select(c => (c.ClosedToArrival, c.ClosedToDeparture, c.StopSell)).Single());
        Assert.Single(db.StayDayClosures);
    }

    [Fact]
    public async Task MaxStayRows_RejectOverlap_InvalidValues_AndMinAboveMaxAcrossRows()
    {
        await using var db = Db();
        var service = Service(db);

        var overlapping = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(5), EndDate = D(10), MaxNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(10), EndDate = D(12), MaxNights = 4 }]);
        Assert.Equal("Satır 1 ve 2: oda 101 için en çok gece tarihleri çakışıyor.", Assert.Single(overlapping.Errors));

        var invalid = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(5), EndDate = D(5), MaxNights = StayRules.MaxMaxNights + 1 },
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(-5), EndDate = D(-2), MaxNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.StopSell, StartDate = D(-5), EndDate = D(-2), StopSell = true }]);
        Assert.False(invalid.Success);
        Assert.Contains(invalid.Errors, e => e.StartsWith("Satır 1:") && e.Contains("en çok gece 1 ile"));
        Assert.Contains(invalid.Errors, e => e.StartsWith("Satır 2:") && e.Contains("geçmiş"));
        Assert.Contains(invalid.Errors, e => e.StartsWith("Satır 3:") && e.Contains("geçmiş"));

        // Aynı kayıttaki en az gece satırı en çok geceden büyük olamaz; hiçbir satır yazılmaz.
        var conflict = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(5), EndDate = D(10), MaxNights = 3 },
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(8), EndDate = D(12), MinNights = 5 },
            new() { RoomId = 2, Action = BulkCalendarAction.StopSell, StartDate = D(5), EndDate = D(5), StopSell = true }]);
        Assert.False(conflict.Success);
        Assert.Contains(conflict.Errors, e => e.StartsWith("Oda 101 için") && e.Contains("en az gece (5) en çok geceden (3) büyük olamaz"));
        Assert.Empty(db.StayRestrictions);
        Assert.Empty(db.StayDayClosures);

        var together = await service.ApplyAsync([
            new() { RoomId = 1, Action = BulkCalendarAction.MaxStay, StartDate = D(5), EndDate = D(10), MaxNights = 5 },
            new() { RoomId = 1, Action = BulkCalendarAction.MinStay, StartDate = D(8), EndDate = D(12), MinNights = 5 }]);
        Assert.True(together.Success, string.Join(" ", together.Errors));
    }

    [Fact]
    public async Task SingleNightSeason_CanBeEditedAndKeepsInclusiveOverlap()
    {
        await using var db = Db();
        db.RoomPricings.AddRange(
            new RoomPricing { RoomId = 1, StartDate = D(10), EndDate = D(10), Price = 9000 },
            new RoomPricing { RoomId = 1, StartDate = D(12), EndDate = D(14), Price = 9500 });
        await db.SaveChangesAsync();
        var rooms = new RoomRepository(db);
        var pricing = new RoomPricingService(new RoomPricingRepository(db), rooms);
        var single = db.RoomPricings.Single(p => p.StartDate == D(10));

        Assert.True((await pricing.UpdateAsync(new RoomPricingDto { Id = single.Id, RoomId = 1, StartDate = D(11), EndDate = D(11), Price = 9100 })).Success);
        var touching = await pricing.UpdateAsync(new RoomPricingDto { Id = single.Id, RoomId = 1, StartDate = D(11), EndDate = D(12), Price = 9100 });
        Assert.False(touching.Success); // 12. gece diğer sezonda da var (bitiş dahil)
        Assert.False((await pricing.UpdateAsync(new RoomPricingDto { Id = single.Id, RoomId = 1, StartDate = D(11), EndDate = D(10), Price = 9100 })).Success);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSql_RejectsOtherTenantsRooms_AndAppliesAllRowsOrNone()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "bulk-a", Name = "A", IsActive = true },
                new Tenant { Id = b, Slug = "bulk-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();
            int roomA, roomB;
            await using (var hotelA = new ApplicationDbContext(options, new TestTenant(a)))
            {
                var room = new Room { RoomCode = "A1", Name = "A", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
                hotelA.Rooms.Add(room);
                await hotelA.SaveChangesAsync();
                roomA = room.Id;
            }
            await using (var hotelB = new ApplicationDbContext(options, new TestTenant(b)))
            {
                var room = new Room { RoomCode = "B1", Name = "B", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
                hotelB.Rooms.Add(room);
                await hotelB.SaveChangesAsync();
                roomB = room.Id;
            }

            await using var dbA = new ApplicationDbContext(options, new TestTenant(a));
            var service = new RoomCalendarBulkService(dbA, Availability(a));

            // B'nin odası A'nın formunda "oda seçin"; A'nın geçerli satırları da yazılmaz.
            var foreign = await service.ApplyAsync([
                new() { RoomId = roomA, Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(6), Price = 1500 },
                new() { RoomId = roomB, Action = BulkCalendarAction.Close, StartDate = D(5), EndDate = D(6) }]);
            Assert.Equal("Satır 2: oda seçin.", Assert.Single(foreign.Errors));

            var ok = await service.ApplyAsync([
                new() { RoomId = roomA, Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(6), Price = 1500.50m },
                new() { RoomId = roomA, Action = BulkCalendarAction.Close, StartDate = D(8), EndDate = D(9) },
                new() { RoomId = roomA, Action = BulkCalendarAction.MinStay, StartDate = D(10), EndDate = D(15), MinNights = 2 }]);
            Assert.True(ok.Success, string.Join(" ", ok.Errors));
            Assert.Equal((1, 2, 1), (ok.PricesCreated, ok.NightsClosed, ok.StayRulesSet));

            await using var readA = new ApplicationDbContext(options, new TestTenant(a));
            var season = await readA.RoomPricings.SingleAsync();
            Assert.Equal((1500.50m, a), (season.Price, season.TenantId));
            Assert.Equal(new[] { D(8), D(9) }, await readA.BlockedDates.OrderBy(x => x.StartDate).Select(x => x.StartDate).ToListAsync());
            await using var readB = new ApplicationDbContext(options, new TestTenant(b));
            Assert.Empty(await readB.RoomPricings.ToListAsync());
            Assert.Empty(await readB.BlockedDates.ToListAsync());
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static TenantAvailabilityCache Availability(Guid? tenant = null) =>
        new(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()),
            tenant is { } id ? new TestTenant(id) : SingleTenantCompatibility.CreateContext()));

    private static RoomCalendarBulkService Service(ApplicationDbContext db) => new(db, Availability());

    private static ApplicationDbContext Db()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("bulk-" + Guid.NewGuid())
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

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
