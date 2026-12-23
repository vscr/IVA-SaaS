extern alias WebHost;
using System.Reflection;
using System.Security.Claims;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using Builder = WebHost::IVA.HotelManagement.Web.Services.PricesPageBuilder;
using PricesController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.PricesController;
using RatePlanController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.RatePlanController;
using RequirePermission = WebHost::IVA.HotelManagement.Web.Infrastructure.RequirePermissionAttribute;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// Fiyatlar sayfası (23.11.2026), servis düzeyi (EF InMemory; gerçek HTTP hattı PriceSimplificationHttpTests,
// PriceSeasonByTypeHttpTests, RatePlanPageHttpTests). Gecelik fiyat tablosu tipin bütün odalarına yazar, hepsi-ya-hiçbiri,
// başka otelin tipi/odası bulunamaz; kayıtlı tipin formu fiyatı sıfırlamaz; seçenek yönü yüzdeyi işaretler; sezon kartı
// ad + tarihle gruplanır; düzenlenen sezonun kayıtları yenileriyle aynı işlemde değişir; bölümler izne göre kurulur.
public sealed class PricesPageTests
{
    // ===== 1. Gecelik fiyat =====

    [Fact]
    public async Task NightlyTypeRowReachesEveryRoomOfTheTypeAndTypelessRowOnlyItsRoom()
    {
        await using var db = Db("nightly-" + Guid.NewGuid(), Guid.NewGuid());
        var (type, r1, r2, r3, free) = await SeedAsync(db);
        var result = await Service(db).SavePricesAsync([
            new() { TypeId = type, BasePrice = 2400.5m, BaseGuestCount = 3, ExtraGuestPrice = 150, PriceIncludesBreakfast = true },
            new() { RoomId = free, BasePrice = 900, BaseGuestCount = 1, ExtraGuestPrice = 0, PriceIncludesBreakfast = false }]);
        Assert.True(result.Success, string.Join(" ", result.Errors.Select(e => e.Message)));
        Assert.Equal(4, result.UpdatedRooms);
        db.ChangeTracker.Clear();
        var stored = await db.RoomTypes.SingleAsync();
        Assert.Equal((2400.5m, 3, 150m, true), (stored.BasePrice, stored.BaseGuestCount, stored.ExtraGuestPrice, stored.PriceIncludesBreakfast));
        var rooms = await db.Rooms.ToDictionaryAsync(r => r.Id);
        foreach (var id in new[] { r1, r2, r3 })   // pasif oda (r3) da tipin değerini alır
            Assert.Equal((2400.5m, 3, 150m, true, 45m),
                (rooms[id].BasePrice, rooms[id].BaseGuestCount, rooms[id].ExtraGuestPrice, rooms[id].PriceIncludesBreakfast, rooms[id].BreakfastPricePerPersonPerNight));
        Assert.Equal((900m, 1, 0m, false, 35m),
            (rooms[free].BasePrice, rooms[free].BaseGuestCount, rooms[free].ExtraGuestPrice, rooms[free].PriceIncludesBreakfast, rooms[free].BreakfastPricePerPersonPerNight));

        // Aynı değerler yeniden: hiçbir oda değişmez. Boş kahvaltı ücreti odalarınkini korur.
        var again = await Service(db).SavePricesAsync([new() { TypeId = type, BasePrice = 2400.5m, BaseGuestCount = 3, ExtraGuestPrice = 150, PriceIncludesBreakfast = true }]);
        Assert.Equal((true, 0), (again.Success, again.UpdatedRooms));
    }

    [Fact]
    public async Task NightlyRejectsInvalidRowsAndWritesNothing()
    {
        await using var db = Db("nightly-invalid-" + Guid.NewGuid(), Guid.NewGuid());
        var (type, r1, _, _, free) = await SeedAsync(db);
        var result = await Service(db).SavePricesAsync([
            new() { TypeId = type, BasePrice = 0, BaseGuestCount = 2, ExtraGuestPrice = 0 },
            new() { RoomId = free, BasePrice = 950.555m, BaseGuestCount = 9, ExtraGuestPrice = -1 },
            new() { TypeId = type, RoomId = free, BasePrice = 10, BaseGuestCount = 1 }]);
        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => (e.Row, e.Field, e.Message) == (0, "BasePrice", "Gecelik fiyat 0'dan büyük olmalı."));
        Assert.Contains(result.Errors, e => (e.Row, e.Field) == (1, "BasePrice"));
        Assert.Contains(result.Errors, e => (e.Row, e.Field) == (1, "ExtraGuestPrice"));
        Assert.Contains(result.Errors, e => e.Row == 2 && e.Field == "");
        // Kapasite: tipin odasından büyük kişi sayısı; geçerli satır da yazılmaz.
        var capacity = await Service(db).SavePricesAsync([
            new() { TypeId = type, BasePrice = 3000, BaseGuestCount = 4, ExtraGuestPrice = 0 },
            new() { RoomId = free, BasePrice = 1200, BaseGuestCount = 2, ExtraGuestPrice = 0 }]);
        Assert.False(capacity.Success);
        Assert.Contains(capacity.Errors, e => (e.Row, e.Field, e.Message) == (0, "BaseGuestCount", "Fiyata dahil kişi, tipin kapasitesinden (3) büyük olamaz."));
        db.ChangeTracker.Clear();
        Assert.Equal(2000m, (await db.Rooms.SingleAsync(r => r.Id == r1)).BasePrice);
        Assert.Equal(1000m, (await db.Rooms.SingleAsync(r => r.Id == free)).BasePrice);
        Assert.Equal(2000m, (await db.RoomTypes.SingleAsync()).BasePrice);
    }

    [Fact]
    public async Task NightlyCannotReachAnotherHotelsTypeOrRoom()
    {
        var name = "nightly-tenant-" + Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        (int Type, int R1, int R2, int R3, int Free) foreign;
        await using (var other = Db(name, b)) foreign = await SeedAsync(other);
        await using var db = Db(name, a);
        var own = await SeedAsync(db);

        var typeResult = await Service(db).SavePricesAsync([
            new() { TypeId = own.Type, BasePrice = 5000, BaseGuestCount = 2, ExtraGuestPrice = 0 },
            new() { TypeId = foreign.Type, BasePrice = 1, BaseGuestCount = 1, ExtraGuestPrice = 0 }]);
        Assert.Equal((1, "Oda tipi bulunamadı. Sayfayı yenileyin."), (Assert.Single(typeResult.Errors).Row, typeResult.Errors[0].Message));
        var roomResult = await Service(db).SavePricesAsync([new() { RoomId = foreign.Free, BasePrice = 1, BaseGuestCount = 1, ExtraGuestPrice = 0 }]);
        Assert.Equal("Oda bulunamadı. Sayfayı yenileyin.", Assert.Single(roomResult.Errors).Message);
        // Tipli oda satırı (oda artık tipe bağlı) da reddedilir: fiyatı tipten gelir.
        var typedRow = await Service(db).SavePricesAsync([new() { RoomId = own.R1, BasePrice = 1, BaseGuestCount = 1, ExtraGuestPrice = 0 }]);
        Assert.StartsWith("Bu oda artık bir oda tipine bağlı", Assert.Single(typedRow.Errors).Message);

        db.ChangeTracker.Clear();
        Assert.All(await db.Rooms.IgnoreQueryFilters().Where(r => r.RoomTypeId != null).ToListAsync(), r => Assert.Equal(2000m, r.BasePrice));
        Assert.All(await db.RoomTypes.IgnoreQueryFilters().ToListAsync(), t => Assert.Equal(2000m, t.BasePrice));
        Assert.All(await db.Rooms.IgnoreQueryFilters().Where(r => r.RoomTypeId == null).ToListAsync(), r => Assert.Equal(1000m, r.BasePrice));
    }

    // ===== Oda tipi formu: kayıtlı tipin fiyatı formdan gelmez =====

    [Fact]
    public async Task SavingAnExistingTypeWithoutPriceFieldsKeepsTheStoredPrice()
    {
        await using var db = Db("type-keep-" + Guid.NewGuid(), Guid.NewGuid());
        var (type, r1, r2, _, free) = await SeedAsync(db);
        var service = Service(db);
        // Kayıtlı tipin formu: fiyat alanı yok → bağlanan DTO'da fiyat 0/varsayılan; RoomTypeController KeepStoredPrices'ı işaretler.
        var form = new RoomTypeEditDto
        {
            Id = type, Name = "Bungalov", SortOrder = 7, Capacity = 3, MaxChildren = 0, BedLayout = "Çift kişilik",
            RoomIds = [r1, r2, free], KeepStoredPrices = true
        };
        var saved = await service.SaveAsync(form, false);
        Assert.True(saved.Success, saved.Error);
        db.ChangeTracker.Clear();
        var stored = await db.RoomTypes.SingleAsync();
        Assert.Equal((7, "Çift kişilik"), (stored.SortOrder, stored.BedLayout));
        Assert.Equal((2000m, 2, 100m, true), (stored.BasePrice, stored.BaseGuestCount, stored.ExtraGuestPrice, stored.PriceIncludesBreakfast));
        var rooms = await db.Rooms.Where(r => r.RoomTypeId == type).ToListAsync();
        Assert.Contains(rooms, r => r.Id == free);                        // yeni bağlanan oda tipin kayıtlı fiyatını alır
        Assert.All(rooms, r => Assert.Equal((2000m, 2, 100m, true), (r.BasePrice, r.BaseGuestCount, r.ExtraGuestPrice, r.PriceIncludesBreakfast)));
        Assert.All(rooms, r => Assert.Equal(r.Id == free ? 35m : 45m, r.BreakfastPricePerPersonPerNight));

        // Kurcalanmış fiyat da yok sayılır.
        form = new RoomTypeEditDto { Id = type, Name = "Bungalov", Capacity = 3, BasePrice = 1, ExtraGuestPrice = 0, BaseGuestCount = 1,
            RoomIds = [r1, r2, free], KeepStoredPrices = true };
        Assert.True((await service.SaveAsync(form, true)).Success);
        db.ChangeTracker.Clear();
        Assert.All(await db.Rooms.Where(r => r.RoomTypeId == type).ToListAsync(), r => Assert.Equal((2000m, r.Id == free ? 35m : 45m), (r.BasePrice, r.BreakfastPricePerPersonPerNight)));

        // Yeni tip (Id 0) formdaki fiyatla oluşur; KeepStoredPrices yeni tipte etkisizdir.
        var created = await service.SaveAsync(new RoomTypeEditDto { Name = "Suit", Capacity = 2, BaseGuestCount = 2, BasePrice = 3200, KeepStoredPrices = true }, false);
        Assert.True(created.Success, created.Error);
        Assert.Equal(3200m, (await db.RoomTypes.AsNoTracking().SingleAsync(t => t.Id == created.Id!.Value)).BasePrice);
    }

    [Fact]
    public void RoomTypeControllerAlwaysKeepsStoredPricesForAnExistingType()
    {
        var source = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(),
            "IVA.HotelManagement.Web", "Controllers", "Admin", "RoomTypeController.cs"));
        Assert.Contains("dto.KeepStoredPrices = dto.Id != 0;", source);
    }

    // ===== 3. Seçenekler: yön + işaretsiz yüzde =====

    [Theory]
    [InlineData("cheaper", 10, -10, null)]
    [InlineData("cheaper", -10, -10, null)]
    [InlineData("pricier", 15, 15, null)]
    [InlineData("same", 40, 0, null)]
    [InlineData(null, -12.5, -12.5, null)]   // yön yoksa (eski form, API) yüzde olduğu gibi
    [InlineData("cheaper", 0, 0, "Ne kadar ucuz olacağını yüzde olarak girin (ör. 10).")]
    [InlineData("pricier", 0, 0, "Ne kadar pahalı olacağını yüzde olarak girin (ör. 15).")]
    [InlineData("cheaper", 95, -95, "İndirim en fazla %90 olabilir.")]
    [InlineData("pricier", 120, 120, "Fark en fazla %100 olabilir.")]
    [InlineData("yukarı", 10, 10, "Fiyatın Standart'a göre nasıl olacağını seçin.")]
    public void OptionDirectionSignsThePercent(string? direction, double amount, double signed, string? error)
    {
        var dto = new RatePlanDto { Name = "Seçenek", AdjustmentPercent = (decimal)amount };
        var result = RatePlanController.ApplyDirection(dto, direction);
        Assert.Equal((decimal)signed, dto.AdjustmentPercent);
        Assert.Equal(error, result?.Message);
        if (error != null) Assert.Equal(RatePlanValidation.Percent, result!.Field);
        if (error == null) Assert.Equal(RatePlanPricing.Apply(2000, dto.AdjustmentPercent), RatePlanPricing.Apply(2000, (decimal)signed));
    }

    // ===== 2. Sezonlar: kartlar ve düzenleme =====

    [Fact]
    public void SeasonCardsGroupRoomRecordsByNameAndDates()
    {
        var day = new DateTime(2027, 6, 1);
        RoomListDto Room(int id, string code, int? type, string? typeName) =>
            new() { Id = id, RoomCode = code, Name = "Oda " + code, RoomTypeId = type, RoomTypeName = typeName, BasePrice = 1000, IsActive = true };
        var targets = PricingTargets.Build([Room(1, "101", 5, "Bungalov"), Room(2, "102", 5, "Bungalov"), Room(3, "201", 6, "Aile suiti"), Room(4, "301", null, null)]);
        RoomPricingListDto Prices(int room, params (int Id, int Start, int End, decimal Price, string? Name)[] rows) => new()
        {
            RoomId = room,
            Pricings = rows.Select(r => new RoomPricingDto { Id = r.Id, RoomId = room, StartDate = day.AddDays(r.Start), EndDate = day.AddDays(r.End), Price = r.Price, SeasonName = r.Name }).ToList()
        };
        var cards = Builder.Cards(PricingTargets.Seasons(targets, [
            Prices(1, (11, 0, 90, 2800, "Yaz"), (14, 200, 205, 3500, "Yılbaşı")),
            Prices(2, (12, 0, 90, 2800, "Yaz")),
            Prices(3, (13, 0, 90, 4000, "Yaz")),
            Prices(4, (15, 0, 90, 1500, "Yaz"), (16, 30, 31, 1700, null))]));

        Assert.Equal(3, cards.Count);
        var summer = cards[0];
        Assert.Equal(("Yaz", day, day.AddDays(90)), (summer.Name, summer.StartDate, summer.EndDate));
        Assert.Equal("11,12,13,15", summer.Key);
        Assert.Equal(new[] { ("t6", 4000m), ("t5", 2800m), ("r4", 1500m) }, summer.Lines.Select(l => (l.Target.Key, l.Price)));   // tipler ada göre, sonra tipsiz oda
        Assert.False(summer.Differs);
        Assert.Equal((null as string, "16"), (cards[1].Name, cards[1].Key));
        var newYear = cards[2];
        Assert.Equal(("Yılbaşı", "14"), (newYear.Name, newYear.Key));
        var line = Assert.Single(newYear.Lines);
        Assert.True(line.Differs);                                     // yalnız 101'de: "odalarda farklı"
        Assert.Equal(new[] { "Oda 101" }, line.RoomNames);
        Assert.Equal(new[] { "Oda 102" }, line.MissingRoomNames);
        Assert.True(newYear.Differs);
        var single = Assert.Single(newYear.ByTarget);                 // kartta tek eşleştirme: "Bungalov: 3.500 ₺ (Oda 101) · Oda 102: sezon yok"
        Assert.True(single.Split);
        Assert.Equal((3500m, "Oda 101"), (single.Prices[0].Price, string.Join(", ", single.Prices[0].Rooms)));
        Assert.Equal(new[] { "Oda 102" }, single.NoSeasonRooms);
        Assert.All(summer.ByTarget, t => Assert.False(t.Split));
    }

    [Fact]
    public void SeasonCardPairsEachPriceWithItsRoomsAndShortensRoomNames()
    {
        var day = new DateTime(2027, 6, 1);
        RoomListDto Room(int id, string name) =>
            new() { Id = id, RoomCode = id.ToString(), Name = name, RoomTypeId = 7, RoomTypeName = "Deniz Manzaralı", BasePrice = 3000, IsActive = true };
        var targets = PricingTargets.Build([Room(1, "Deniz Manzaralı 201"), Room(2, "Deniz Manzaralı 202"), Room(3, "Deniz Manzaralı 203"),
            Room(4, "Deniz Manzaralı"), Room(5, "Deniz Manzaralıköşk")]);
        RoomPricingListDto Prices(int room, int id, decimal price) => new()
        {
            RoomId = room,
            Pricings = [new RoomPricingDto { Id = id, RoomId = room, StartDate = day, EndDate = day.AddDays(30), Price = price, SeasonName = "Yaz" }]
        };
        var card = Assert.Single(Builder.Cards(PricingTargets.Seasons(targets, [Prices(1, 11, 3600), Prices(2, 12, 3600), Prices(3, 13, 3900)])));
        Assert.True(card.Differs);
        var target = Assert.Single(card.ByTarget);
        Assert.True(target.Split);
        Assert.Equal(new[] { (3600m, "201, 202"), (3900m, "203") }, target.Prices.Select(p => (p.Price, string.Join(", ", p.Rooms))));
        // Adı tipin adıyla aynı ya da tip adına bitişik oda kısaltılmaz.
        Assert.Equal(new[] { "Deniz Manzaralı", "Deniz Manzaralıköşk" }, target.NoSeasonRooms);
    }

    [Fact]
    public async Task EditingASeasonReplacesItsRecordsInOneStepAndRefusesForeignIds()
    {
        var name = "season-edit-" + Guid.NewGuid();
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var start = DateTime.Today.AddDays(20);
        int foreignPricing;
        await using (var other = Db(name, b))
        {
            var room = new Room { RoomCode = "B1", Name = "B", Capacity = 2, BaseGuestCount = 2, BasePrice = 900, IsActive = true };
            other.Rooms.Add(room); await other.SaveChangesAsync();
            var p = new RoomPricing { RoomId = room.Id, StartDate = start, EndDate = start.AddDays(2), Price = 777, SeasonName = "Bayram" };
            other.RoomPricings.Add(p); await other.SaveChangesAsync(); foreignPricing = p.Id;
        }
        await using var db = Db(name, a);
        var (type, r1, r2, _, _) = await SeedAsync(db);
        var service = new RoomCalendarBulkService(db, new TenantAvailabilityCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new TestTenant(a))));
        BulkCalendarRowDto Row(decimal price, int from, int to) => new()
        {
            Action = BulkCalendarAction.SetPrice, RoomTypeIds = [type], StartDate = start.AddDays(from), EndDate = start.AddDays(to), Price = price, SeasonName = "Bayram"
        };
        var first = await service.ApplyAsync([Row(2500, 0, 2)]);
        Assert.True(first.Success, string.Join(" ", first.Errors));
        var ids = await db.RoomPricings.AsNoTracking().Select(p => p.Id).ToListAsync();
        Assert.Equal(2, ids.Count);   // tipin iki aktif odası (pasif oda hariç)

        // Düzenleme kendi tarihleriyle çakışmaz: eski kayıtlar silinip yenileri yazılır.
        var edited = await service.ApplyAsync([Row(2600, 0, 3)], false, ids);
        Assert.True(edited.Success, string.Join(" ", edited.Errors));
        db.ChangeTracker.Clear();
        var now = await db.RoomPricings.AsNoTracking().OrderBy(p => p.RoomId).ToListAsync();
        Assert.Equal(new[] { r1, r2 }, now.Select(p => p.RoomId));
        Assert.All(now, p => Assert.Equal((2600m, start.AddDays(3)), (p.Price, p.EndDate.Date)));
        Assert.DoesNotContain(now, p => ids.Contains(p.Id));

        // Başka otelin kaydı ya da artık olmayan kayıt: reddedilir, hiçbir şey değişmez.
        var current = now.Select(p => p.Id).ToList();
        foreach (var replacing in new[] { current.Append(foreignPricing).ToList(), ids })
        {
            var refused = await service.ApplyAsync([Row(1, 0, 1)], true, replacing);
            Assert.Equal("Düzenlenen sezon bulunamadı; başka bir işlemde değişmiş olabilir. Sayfayı yenileyin.", Assert.Single(refused.Errors));
        }
        db.ChangeTracker.Clear();
        Assert.Equal(current.Order(), (await db.RoomPricings.AsNoTracking().Select(p => p.Id).ToListAsync()).Order());
        Assert.Equal(777m, (await db.RoomPricings.IgnoreQueryFilters().AsNoTracking().SingleAsync(p => p.Id == foreignPricing)).Price);
    }

    // ===== İzinler =====

    [Theory]
    [InlineData(true, true, false, false, true, true, false, false)]    // yalnız oda izni: gecelik (düzenlenir), sezon/seçenek yok
    [InlineData(true, false, false, false, true, false, false, false)]  // oda görüntüleme: gecelik salt okunur
    [InlineData(false, false, true, true, false, false, true, true)]    // yalnız fiyat izni: sezon + seçenek, gecelik yok
    [InlineData(false, false, true, false, false, false, true, false)]  // fiyat görüntüleme: salt okunur
    public async Task ManagerSeesOnlyTheSectionsItsPermissionsAllow(bool roomsView, bool roomsEdit, bool pricingView, bool pricingEdit,
        bool nightly, bool nightlyEdit, bool pricing, bool pricingEditable)
    {
        await using var db = Db("prices-perm-" + Guid.NewGuid(), Guid.NewGuid());
        var granted = new Dictionary<string, bool>
        {
            ["rooms.view"] = roomsView, ["rooms.edit"] = roomsEdit, ["pricing.view"] = pricingView, ["pricing.edit"] = pricingEdit
        };
        var model = await PageBuilder(db, new Permissions(key => granted.GetValueOrDefault(key))).BuildAsync(Principal("Manager"));
        Assert.Equal((nightly, nightlyEdit, pricing, pricingEditable), (model.CanViewRooms, model.CanEditRooms, model.CanViewPricing, model.CanEditPricing));
        Assert.Equal(nightly, model.Nightly.Count > 0);
        Assert.Equal(pricing, model.Options != null);
        Assert.Equal(nightly ? 1 : 0, model.NightlyNo);
        Assert.Equal(pricing ? (nightly ? 2 : 1) : 0, model.SeasonNo);

        // Admin her şeyi görür.
        var admin = await PageBuilder(db, new Permissions(_ => false)).BuildAsync(Principal("Admin"));
        Assert.True(admin.CanViewRooms && admin.CanEditRooms && admin.CanViewPricing && admin.CanEditPricing);
    }

    [Fact]
    public void EndpointsRequireTheMatchingPermission()
    {
        string[] Keys(MethodInfo method) => (string[])typeof(RequirePermission)
            .GetField("_permissionKeys", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(method.GetCustomAttribute<RequirePermission>() ?? method.DeclaringType!.GetCustomAttribute<RequirePermission>())!;
        Assert.Equal(new[] { "rooms.view", "pricing.view" }, Keys(typeof(PricesController).GetMethod(nameof(PricesController.Index))!));
        Assert.Equal(new[] { "rooms.edit" }, Keys(typeof(PricesController).GetMethod(nameof(PricesController.Nightly))!));
        Assert.Equal(new[] { "pricing.edit" }, Keys(typeof(PricesController).GetMethod(nameof(PricesController.Season))!));
        foreach (var action in new[] { "Create", "Update", "SetActive", "Delete" })
            Assert.Equal(new[] { "pricing.edit" }, Keys(typeof(RatePlanController).GetMethod(action)!));
        var roles = typeof(PricesController).GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()!.Roles;
        Assert.Equal("Admin,Manager", roles);   // Staff rol düzeyinde reddedilir
    }

    // ===== Yardımcılar =====

    private static ClaimsPrincipal Principal(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u"), new Claim(ClaimTypes.Role, role)], "Test"));

    private static Builder PageBuilder(ApplicationDbContext db, IPermissionService permissions)
    {
        var rooms = new List<RoomListDto>
        {
            new() { Id = 1, RoomCode = "101", Name = "Çınar", RoomTypeId = 5, RoomTypeName = "Bungalov", BasePrice = 2000, Capacity = 4, BaseGuestCount = 2, IsActive = true },
            new() { Id = 2, RoomCode = "301", Name = "Defne", BasePrice = 1000, Capacity = 2, BaseGuestCount = 2, IsActive = true }
        };
        return new Builder(
            Stub.For<IRoomService>(m => m.Name == nameof(IRoomService.GetAllActiveRoomsAsync) ? Task.FromResult<IEnumerable<RoomListDto>>(rooms) : throw new NotSupportedException(m.Name)),
            Stub.For<IRoomTypeService>(m => m.Name == nameof(IRoomTypeService.GetOptionsAsync)
                ? Task.FromResult(new List<RoomTypeOptionDto> { new() { Id = 5, Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000 } })
                : throw new NotSupportedException(m.Name)),
            Stub.For<IRoomPricingService>(m => m.Name == nameof(IRoomPricingService.GetAllPricingsAsync) ? Task.FromResult(new List<RoomPricingListDto>()) : throw new NotSupportedException(m.Name)),
            Stub.For<IStayRuleService>(m => m.Name switch
            {
                nameof(IStayRuleService.ListUpcomingAsync) => Task.FromResult(new List<StayRestrictionListDto>()),
                nameof(IStayRuleService.ListUpcomingClosuresAsync) => Task.FromResult(new List<StayDayClosureListDto>()),
                _ => throw new NotSupportedException(m.Name)
            }),
            Stub.For<IRatePlanService>(m => m.Name switch
            {
                nameof(IRatePlanService.GetAllAsync) => Task.FromResult(new List<RatePlanDto>()),
                nameof(IRatePlanService.EmptyTranslationsAsync) => Task.FromResult(new List<RatePlanTranslationInput>()),
                nameof(IRatePlanService.GetActiveAsync) => Task.FromResult(new List<ActiveRatePlan>()),
                _ => throw new NotSupportedException(m.Name)
            }),
            null!,   // "Fiyatı dene" isteği yok: PriceCheckService çağrılmaz
            permissions,
            db);
    }

    private sealed class Permissions(Func<string, bool> can) : IPermissionService
    {
        public Task<bool> HasPermissionAsync(string roleName, string permissionKey) => Task.FromResult(roleName == "Manager" && can(permissionKey));
        public Task<List<Permission>> GetAllPermissionsAsync() => throw new NotSupportedException();
        public Task<List<RolePermission>> GetRolePermissionsAsync(string roleName) => throw new NotSupportedException();
        public Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted) => throw new NotSupportedException();
        public Task ResetRolePermissionsToDefaultsAsync(string roleName) => throw new NotSupportedException();
        public Task SeedPermissionsAsync() => throw new NotSupportedException();
    }

    // Bungalov tipi: iki aktif + bir pasif oda (2.000 ₺, 2 kişi, ek kişi 100, kahvaltı dahil, kahvaltı ücreti 45); tipsiz oda 1.000 ₺.
    private static async Task<(int Type, int R1, int R2, int R3, int Free)> SeedAsync(ApplicationDbContext db)
    {
        var type = new RoomType { Name = "Bungalov", Capacity = 3, BaseGuestCount = 2, BasePrice = 2000, ExtraGuestPrice = 100, PriceIncludesBreakfast = true };
        db.RoomTypes.Add(type);
        await db.SaveChangesAsync();
        Room Typed(string code, bool active, int capacity) => new()
        {
            RoomCode = code, Name = "Oda " + code, Capacity = capacity, BaseGuestCount = 2, BasePrice = 2000, ExtraGuestPrice = 100,
            PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 45, IsActive = active, RoomTypeId = type.Id
        };
        var r1 = Typed("101", true, 3); var r2 = Typed("102", true, 3); var r3 = Typed("103", false, 3);
        var free = new Room { RoomCode = "201", Name = "Defne", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, BreakfastPricePerPersonPerNight = 35, IsActive = true };
        db.Rooms.AddRange(r1, r2, r3, free);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (type.Id, r1.Id, r2.Id, r3.Id, free.Id);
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
