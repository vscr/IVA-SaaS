using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 2. aşama: "Bu oda için oda tipi oluştur". Tip odanın kayıtlı değerlerini (fiyat, kapasite,
// kişi sayıları, ek kişi, kahvaltı, alan/yatak/manzara, çeviriler) alır ve oda tipe bağlanır; odanın değerleri değişmez.
// Aynı adlı tip varsa oda kodu eklenir. Tipli oda, başka otelin odası ve bulunmayan oda reddedilir, hiçbir şey yazılmaz.
public sealed class RoomTypeFromRoomTests
{
    [Fact]
    public async Task CreatesTheTypeFromTheSavedRoomValuesAndLinksTheRoom()
    {
        await using var db = Db("type-from-room-" + Guid.NewGuid(), Guid.NewGuid());
        var english = new Language { Code = "en", Name = "English", NativeName = "English", IsActive = true };
        var german = new Language { Code = "de", Name = "Deutsch", NativeName = "Deutsch", IsActive = false };
        db.Languages.AddRange(new Language { Code = "tr", Name = "Türkçe", NativeName = "Türkçe", IsDefault = true, IsActive = true }, english, german);
        db.RoomTypes.Add(new RoomType { Name = "Standart", SortOrder = 4, BasePrice = 500 });
        var room = new Room
        {
            RoomCode = "B1", Name = "Defne Bungalov", Capacity = 4, BaseGuestCount = 2, MaxChildren = 2, BasePrice = 3250.5m,
            ExtraGuestPrice = 400, PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 175, AreaSqm = 38,
            BedLayout = "1 çift + 2 tek", ViewDescription = "Bahçe", Description = "Odanın kendi açıklaması"
        };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        db.RoomTranslations.Add(new RoomTranslation { RoomId = room.Id, LanguageId = english.Id, Name = "Defne Bungalow", BedLayout = "1 double + 2 single", ViewDescription = "Garden" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await Service(db).CreateForRoomAsync(room.Id);

        Assert.True(result.Success, result.Error);
        db.ChangeTracker.Clear();
        var type = await db.RoomTypes.AsNoTracking().Include(t => t.Translations).SingleAsync(t => t.Id == result.Id);
        Assert.Equal("Defne Bungalov", type.Name);
        Assert.Equal(5, type.SortOrder);
        Assert.Equal((4, 2, 2), (type.Capacity, type.BaseGuestCount, type.MaxChildren));
        Assert.Equal((3250.5m, 400m, true), (type.BasePrice, type.ExtraGuestPrice, type.PriceIncludesBreakfast));
        Assert.Equal((38, "1 çift + 2 tek", "Bahçe"), (type.AreaSqm, type.BedLayout, type.ViewDescription));
        var tr = Assert.Single(type.Translations);
        Assert.Equal(english.Id, tr.LanguageId);
        Assert.Equal(("Defne Bungalow", "1 double + 2 single", "Garden"), (tr.Name, tr.BedLayout, tr.ViewDescription));

        // Oda tipe bağlandı; değerleri ve çevirisi aynı kaldı (kahvaltı ücreti dahil).
        var saved = await db.Rooms.AsNoTracking().Include(r => r.Translations).SingleAsync(r => r.Id == room.Id);
        Assert.Equal(type.Id, saved.RoomTypeId);
        Assert.Equal((3250.5m, 400m, 175m, true), (saved.BasePrice, saved.ExtraGuestPrice, saved.BreakfastPricePerPersonPerNight, saved.PriceIncludesBreakfast));
        Assert.Equal((4, 2, 2, 38), (saved.Capacity, saved.BaseGuestCount, saved.MaxChildren, saved.AreaSqm ?? 0));
        Assert.Equal("Odanın kendi açıklaması", saved.Description);
        var roomTr = Assert.Single(saved.Translations);
        Assert.Equal(("Defne Bungalow", "1 double + 2 single", "Garden"), (roomTr.Name, roomTr.BedLayout, roomTr.ViewDescription));

        // Tip formu kahvaltı ücretini odadan okur: tek odalı tipte ortak değer odanınki.
        var edit = await Service(db).GetForEditAsync(type.Id);
        Assert.NotNull(edit); Assert.Null(edit!.GetType().GetProperty("BreakfastPricePerPersonPerNight"));
    }

    [Fact]
    public async Task UsesTheRoomCodeWhenTheNameIsTakenAndRejectsTypedOrMissingRooms()
    {
        await using var db = Db("type-from-room-name-" + Guid.NewGuid(), Guid.NewGuid());
        var taken = new RoomType { Name = "Deniz", BasePrice = 500 };
        db.RoomTypes.AddRange(taken, new RoomType { Name = "Deniz (D2)", BasePrice = 500 });
        db.Rooms.AddRange(
            new Room { RoomCode = "D1", Name = "Deniz", Capacity = 2, BaseGuestCount = 2, BasePrice = 900 },
            new Room { RoomCode = "D2", Name = "Deniz", Capacity = 2, BaseGuestCount = 2, BasePrice = 900 });
        await db.SaveChangesAsync();
        var typed = new Room { RoomCode = "T1", Name = "Tipli", Capacity = 2, BaseGuestCount = 2, BasePrice = 500, RoomTypeId = taken.Id };
        db.Rooms.Add(typed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var ids = await db.Rooms.AsNoTracking().OrderBy(r => r.RoomCode).Select(r => new { r.RoomCode, r.Id }).ToDictionaryAsync(r => r.RoomCode, r => r.Id);

        var first = await Service(db).CreateForRoomAsync(ids["D1"]);
        Assert.True(first.Success, first.Error);
        db.ChangeTracker.Clear();
        var second = await Service(db).CreateForRoomAsync(ids["D2"]);
        Assert.True(second.Success, second.Error);
        db.ChangeTracker.Clear();
        var names = await db.RoomTypes.AsNoTracking().Where(t => t.Id == first.Id || t.Id == second.Id).OrderBy(t => t.Id).Select(t => t.Name).ToListAsync();
        Assert.Equal(new[] { "Deniz (D1)", "Deniz (D2) 2" }, names);

        var count = await db.RoomTypes.CountAsync();
        var again = await Service(db).CreateForRoomAsync(ids["T1"]);
        Assert.Equal((false, "Bu odanın zaten bir oda tipi var."), (again.Success, again.Error));
        var missing = await Service(db).CreateForRoomAsync(999999);
        Assert.Equal((false, "Oda bulunamadı."), (missing.Success, missing.Error));
        db.ChangeTracker.Clear();
        Assert.Equal(count, await db.RoomTypes.CountAsync());
        Assert.Equal(taken.Id, (await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == ids["T1"])).RoomTypeId);
    }

    [Fact]
    public async Task AnotherHotelsRoomIsNotFoundAndNothingIsWritten()
    {
        var name = "type-from-room-tenant-" + Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        int foreignRoom;
        await using (var other = Db(name, b))
        {
            var room = new Room { RoomCode = "X1", Name = "Başka otel", Capacity = 2, BaseGuestCount = 2, BasePrice = 700 };
            other.Rooms.Add(room);
            await other.SaveChangesAsync();
            foreignRoom = room.Id;
        }
        await using var db = Db(name, a);
        var result = await Service(db).CreateForRoomAsync(foreignRoom);
        Assert.Equal((false, "Oda bulunamadı."), (result.Success, result.Error));
        Assert.Empty(await db.RoomTypes.IgnoreQueryFilters().ToListAsync());
    }

    private static RoomTypeService Service(ApplicationDbContext db) => new(db, new RoomRepository(db));

    private static ApplicationDbContext Db(string name, Guid tenantId) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options, new TestTenant(tenantId));

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}

public sealed partial class ChannexIntegrationTests
{
    // 22.11.2026 — 2. aşama, "Bu oda için oda tipi oluştur" Channex bağlı otelde: Channex eşlemesi odaya bağlıdır
    // (ChannelRoomTypeMember). IVA'da tip oluşturmak eşlemeyi, Channex oda tipini ve ARI'yi oluşturan oda değerlerini değiştirmez;
    // yeni ChannelRoomType açılmaz, kanal çağrısı yoktur. Oda sitelerde aynı Channex oda tipiyle satılmaya devam eder.
    [Fact]
    public async Task CreatingAnIvaTypeFromAChannexRoomKeepsTheChannexMapping()
    {
        await using var db = await DatabaseAsync();
        var before = await db.ChannelRoomTypes.AsNoTracking().Include(t => t.Members)
            .Select(t => new { t.Id, t.ExternalRoomTypeId, t.ExternalRatePlanId, Members = t.Members.Select(m => new { m.RoomId, m.IsActive }).ToList() })
            .ToListAsync();
        var room = await db.Rooms.AsNoTracking().SingleAsync();
        db.ChangeTracker.Clear();

        var result = await new RoomTypeService(db, new RoomRepository(db)).CreateForRoomAsync(1);

        Assert.True(result.Success, result.Error);
        db.ChangeTracker.Clear();
        var after = await db.ChannelRoomTypes.AsNoTracking().Include(t => t.Members)
            .Select(t => new { t.Id, t.ExternalRoomTypeId, t.ExternalRatePlanId, Members = t.Members.Select(m => new { m.RoomId, m.IsActive }).ToList() })
            .ToListAsync();
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before[0].Id, after[0].Id);
        Assert.Equal((RoomTypeId, "rate"), (after[0].ExternalRoomTypeId, after[0].ExternalRatePlanId));
        Assert.Equal((1, true), (Assert.Single(after[0].Members).RoomId, after[0].Members[0].IsActive));
        var saved = await db.Rooms.AsNoTracking().SingleAsync();
        Assert.Equal(result.Id, saved.RoomTypeId);
        Assert.Equal((room.BasePrice, room.Capacity, room.BaseGuestCount, room.ExtraGuestPrice, room.PriceIncludesBreakfast),
            (saved.BasePrice, saved.Capacity, saved.BaseGuestCount, saved.ExtraGuestPrice, saved.PriceIncludesBreakfast));
    }
}
