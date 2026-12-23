using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 2. aşama: Sezon ve takvim oda tipine göre seçer. Tip seçimi kayıt anındaki tipin bütün aktif
// odalarına yazılır (sonradan eklenen oda dahil, pasif oda hariç); başka otelin tipi reddedilir ve hiçbir satır yazılmaz; tipsiz
// oda ayrı seçilir. Kayıtlı sezonlar tip bazında tek satır; tipin bazı odalarında yoksa "odalarda farklı".
public sealed class PriceSeasonByTypeTests
{
    private static DateTime D(int days) => DateTime.Today.AddDays(days);

    private sealed record Seed(int TypeId, int Room1, int Room2, int Inactive, int Free);

    private static async Task<Seed> SeedAsync(ApplicationDbContext db)
    {
        var type = new RoomType { Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000 };
        db.RoomTypes.Add(type);
        await db.SaveChangesAsync();
        Room R(string code, string name, int? typeId, bool active = true) => new()
        {
            RoomCode = code, Name = name, Capacity = 4, BaseGuestCount = 2, BasePrice = typeId == null ? 900 : 2000,
            RoomTypeId = typeId, IsActive = active
        };
        var rooms = new[] { R("101", "Çınar", type.Id), R("102", "Meşe", type.Id), R("103", "Kapalı", type.Id, active: false), R("201", "Defne", null) };
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new(type.Id, rooms[0].Id, rooms[1].Id, rooms[2].Id, rooms[3].Id);
    }

    [Fact]
    public async Task TypeSelectionWritesEveryActiveRoomOfTheTypeAtSaveTime()
    {
        var name = "season-type-" + Guid.NewGuid();
        await using var db = Db(name, Guid.NewGuid(), out var tenant);
        var seed = await SeedAsync(db);

        // Görünümden sonra tipe eklenen oda da kayda girer: tip kayıt anında açılır.
        db.Rooms.Add(new Room { RoomCode = "104", Name = "Yeni", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000, RoomTypeId = seed.TypeId, IsActive = true });
        await db.SaveChangesAsync();
        var added = (await db.Rooms.AsNoTracking().SingleAsync(r => r.RoomCode == "104")).Id;

        var service = Service(db, tenant);
        var row = new BulkCalendarRowDto { RoomTypeIds = [seed.TypeId], Action = BulkCalendarAction.SetPrice, StartDate = D(10), EndDate = D(12), Price = 2500, SeasonName = "Bayram" };

        var preview = await service.PreviewAsync([row]);
        Assert.True(preview.Success, string.Join(" ", preview.Errors));
        Assert.Equal("3 oda · 3 gün", preview.Headline);
        Assert.Empty(db.RoomPricings);                      // önizleme yazmaz

        var result = await service.ApplyAsync([row]);
        Assert.True(result.Success, string.Join(" ", result.Errors));
        Assert.Equal(3, result.PricesCreated);
        var written = await db.RoomPricings.AsNoTracking().Select(p => p.RoomId).OrderBy(id => id).ToListAsync();
        Assert.Equal(new[] { seed.Room1, seed.Room2, added }.OrderBy(id => id), written);
        Assert.DoesNotContain(seed.Inactive, written);
        Assert.DoesNotContain(seed.Free, written);

        // Tipsiz oda ayrı seçilir; tip ile birlikte de seçilebilir (aynı satırda).
        var free = await service.ApplyAsync([new() { RoomIds = [seed.Free], Action = BulkCalendarAction.MinStay, StartDate = D(10), EndDate = D(12), MinNights = 2 }]);
        Assert.True(free.Success, string.Join(" ", free.Errors));
        Assert.Equal(seed.Free, (await db.StayRestrictions.AsNoTracking().SingleAsync()).RoomId);
        var both = await service.ApplyAsync([new() { RoomTypeIds = [seed.TypeId], RoomIds = [seed.Free], Action = BulkCalendarAction.Close, StartDate = D(20), EndDate = D(20) }]);
        Assert.True(both.Success, string.Join(" ", both.Errors));
        Assert.Equal(4, await db.BlockedDates.CountAsync());

        // Kısıt alanları tipte de aynen: hafta günleriyle satış durdurma tipin odalarına gün başına yazılır.
        var stop = await service.ApplyAsync([new() { RoomTypeIds = [seed.TypeId], Action = BulkCalendarAction.StopSell, StartDate = D(30), EndDate = D(36),
            StopSell = true, Weekdays = [D(30).DayOfWeek] }]);
        Assert.True(stop.Success, string.Join(" ", stop.Errors));
        Assert.Equal(3, stop.StopSellSet);
    }

    [Fact]
    public async Task OtherTenantsTypeIsRejectedAndNothingIsWritten()
    {
        var name = "season-type-" + Guid.NewGuid();
        await using var dbB = Db(name, Guid.NewGuid(), out _);
        var foreign = await SeedAsync(dbB);
        await using var dbA = Db(name, Guid.NewGuid(), out var tenantA);
        var own = await SeedAsync(dbA);
        var service = Service(dbA, tenantA);

        var result = await service.ApplyAsync([
            new() { RoomTypeIds = [own.TypeId], Action = BulkCalendarAction.SetPrice, StartDate = D(5), EndDate = D(6), Price = 1500 },
            new() { RoomTypeIds = [foreign.TypeId], Action = BulkCalendarAction.SetPrice, StartDate = D(8), EndDate = D(9), Price = 1500 }]);
        Assert.False(result.Success);
        Assert.Equal("Satır 2: seçilen oda tipi bulunamadı.", Assert.Single(result.Errors));
        Assert.Empty(await dbA.RoomPricings.ToListAsync());
        Assert.Empty(await dbB.RoomPricings.ToListAsync());

        var preview = await service.PreviewAsync([new() { RoomTypeIds = [foreign.TypeId], Action = BulkCalendarAction.Close, StartDate = D(5), EndDate = D(5) }]);
        Assert.False(preview.Success);
        Assert.Equal("Satır 1: seçilen oda tipi bulunamadı.", Assert.Single(preview.Errors));

        // Tipin bütün odaları pasifse satır açık iletiyle reddedilir.
        foreach (var room in await dbA.Rooms.Where(r => r.RoomTypeId == own.TypeId).ToListAsync()) room.IsActive = false;
        await dbA.SaveChangesAsync();
        dbA.ChangeTracker.Clear();
        var empty = await service.ApplyAsync([new() { RoomTypeIds = [own.TypeId], Action = BulkCalendarAction.Close, StartDate = D(5), EndDate = D(5) }]);
        Assert.Equal("Satır 1: seçilen oda tipinde aktif oda yok.", Assert.Single(empty.Errors));
    }

    [Fact]
    public void SavedSeasonsAreGroupedPerTypeAndFlagRoomsThatDiffer()
    {
        var rooms = new List<RoomListDto>
        {
            new() { Id = 1, RoomCode = "101", Name = "Çınar", RoomTypeId = 7, RoomTypeName = "Bungalov", BasePrice = 2000 },
            new() { Id = 2, RoomCode = "102", Name = "Meşe", RoomTypeId = 7, RoomTypeName = "Bungalov", BasePrice = 2000 },
            new() { Id = 3, RoomCode = "201", Name = "Defne", BasePrice = 900 },
            new() { Id = 4, RoomCode = "301", Name = "Süit", RoomTypeId = 8, RoomTypeName = "Aile", RoomTypeSortOrder = -1, BasePrice = 3000 },
        };
        var targets = PricingTargets.Build(rooms);
        Assert.Equal(new[] { "t8", "t7", "r3" }, targets.Select(t => t.Key));
        Assert.Equal(new[] { 1, 2 }, targets[1].RoomIds);

        RoomPricingDto P(int id, int room, int start, int end, decimal price, string? name = null) =>
            new() { Id = id, RoomId = room, StartDate = D(start), EndDate = D(end), Price = price, SeasonName = name };
        var pricings = new List<RoomPricingListDto>
        {
            new() { RoomId = 1, Pricings = [P(10, 1, 5, 9, 2500, "Bayram"), P(11, 1, 20, 22, 2800)] },
            new() { RoomId = 2, Pricings = [P(12, 2, 5, 9, 2500, " Bayram "), P(13, 2, 20, 22, 2900)] },
            new() { RoomId = 3, Pricings = [P(14, 3, 5, 9, 1200)] },
            new() { RoomId = 4, Pricings = [] },
        };
        var groups = PricingTargets.Seasons(targets, pricings);

        Assert.Equal(4, groups.Count);
        var bayram = groups[0];
        Assert.Equal(("t7", "Bayram", 2500m), (bayram.Target.Key, bayram.SeasonName, bayram.Price));
        Assert.Equal(new[] { 10, 12 }, bayram.PricingIds);
        Assert.False(bayram.Differs);

        // Aynı tarihte farklı fiyat: iki satır, ikisi de "odalarda farklı" ve oda adlarıyla.
        Assert.All(groups.Skip(1).Take(2), g => Assert.True(g.Differs));
        Assert.Equal(new[] { "Çınar" }, groups[1].RoomNames); Assert.Equal(new[] { "Meşe" }, groups[1].MissingRoomNames);
        Assert.Equal(new[] { "Meşe" }, groups[2].RoomNames); Assert.Equal(new[] { "Çınar" }, groups[2].MissingRoomNames);

        var free = groups[3];
        Assert.Equal("r3", free.Target.Key); Assert.Equal(new[] { 14 }, free.PricingIds); Assert.False(free.Differs);
    }

    private static TenantAvailabilityCache Availability(ITenantContext tenant) =>
        new(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), tenant));

    private static RoomCalendarBulkService Service(ApplicationDbContext db, ITenantContext tenant) => new(db, Availability(tenant));

    private static ApplicationDbContext Db(string name, Guid tenantId, out ITenantContext tenant)
    {
        tenant = new TestTenant(tenantId);
        return new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options, tenant);
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
