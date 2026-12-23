using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 1. aşama: her fiyat ayarı tek yerde. Oda tipi fiyatın tek düzenlendiği yerdir; tipli
// odada fiyat formdan okunmaz, tip fiyatı kaydedilince ("tümüne uygula" kapalıyken de) tipin bütün odalarına yazılır.
// Fiyat dışı alanlarda anahtar eskisi gibi çalışır. Misafir fiyat hesabı ve Channex gönderimi değişmez.
// 23.11.2026 (Fiyatlar sayfası): oda düzenlemede fiyat hiç formdan okunmaz (tipsiz odanınki de Fiyatlar sayfasında değişir);
// menüde tek "Fiyatlar" bağlantısı ve tek sayfa (/Admin/Prices).
public sealed class PriceSimplificationTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new Scope(Tenant));
    private static RoomFormService Form(ApplicationDbContext db) => new(db, new RoomService(new RoomRepository(db), db, null!));
    private static RoomTypeService Types(ApplicationDbContext db) => new(db, new RoomRepository(db));

    private static async Task<(RoomType Type, Room Typed, Room Free)> SeedAsync(ApplicationDbContext db)
    {
        var type = new RoomType { Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000, ExtraGuestPrice = 150, PriceIncludesBreakfast = true };
        db.RoomTypes.Add(type);
        await db.SaveChangesAsync();
        var typed = new Room { RoomCode = "101", Name = "Çınar", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000, ExtraGuestPrice = 150,
            PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 40, RoomTypeId = type.Id, IsActive = true };
        var free = new Room { RoomCode = "201", Name = "Defne", Capacity = 3, BaseGuestCount = 2, BasePrice = 900, ExtraGuestPrice = 50,
            BreakfastPricePerPersonPerNight = 25, IsActive = true };
        db.Rooms.AddRange(typed, free);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (type, typed, free);
    }

    private static void Tamper(RoomListDto form)
    {
        form.BasePrice = 1; form.BaseGuestCount = 1; form.ExtraGuestPrice = 999;
        form.PriceIncludesBreakfast = false;
    }

    [Fact]
    public async Task TypedRoomPostKeepsStoredPricesEvenWhenTheFormIsTampered()
    {
        await using var db = Db(); var (_, typed, _) = await SeedAsync(db); var service = Form(db);
        var form = (await service.LoadAsync(typed.Id))!;
        Tamper(form); form.Name = "Çınar Süit";
        var saved = await service.SaveAsync(form, false);
        Assert.True(saved.Success, saved.Error);
        db.ChangeTracker.Clear();
        var room = await db.Rooms.SingleAsync(r => r.Id == typed.Id);
        Assert.Equal("Çınar Süit", room.Name);
        Assert.Equal(2000m, room.BasePrice); Assert.Equal(2, room.BaseGuestCount); Assert.Equal(150m, room.ExtraGuestPrice);
        Assert.True(room.PriceIncludesBreakfast); Assert.Equal(40m, room.BreakfastPricePerPersonPerNight);

        // Kapasite odada düzenlenir; tipin standart kişi sayısının altına inemez (sade ileti, fiyat alanı gösterilmez).
        form = (await service.LoadAsync(typed.Id))!; form.Capacity = 1;
        var refused = await service.SaveAsync(form, false);
        Assert.False(refused.Success);
        Assert.Equal("Kapasite, oda tipindeki standart kişi sayısından (2) küçük olamaz.", refused.Error);
    }

    [Fact]
    public async Task UntypedRoomEditKeepsItsStoredPricesAndJoiningATypeTakesTheTypePrices()
    {
        await using var db = Db(); var (type, _, free) = await SeedAsync(db); var service = Form(db);
        // 23.11.2026: tipsiz odanın fiyatı Fiyatlar sayfasında değişir; oda formundan gelen fiyat yok sayılır.
        var form = (await service.LoadAsync(free.Id))!;
        Tamper(form); form.Name = "Defne Ev";
        Assert.True((await service.SaveAsync(form, false)).Success);
        db.ChangeTracker.Clear();
        var room = await db.Rooms.SingleAsync(r => r.Id == free.Id);
        Assert.Equal("Defne Ev", room.Name);
        Assert.Equal(900m, room.BasePrice); Assert.Equal(50m, room.ExtraGuestPrice); Assert.Equal(2, room.BaseGuestCount);
        Assert.Equal(25m, room.BreakfastPricePerPersonPerNight); Assert.False(room.PriceIncludesBreakfast);

        // Tip seçilip kaydedilince fiyat tipten gelir; emekli kahvaltı kolonu korunur.
        form = (await service.LoadAsync(free.Id))!; form.RoomTypeId = type.Id; Tamper(form);
        Assert.True((await service.SaveAsync(form, false)).Success);
        db.ChangeTracker.Clear();
        room = await db.Rooms.SingleAsync(r => r.Id == free.Id);
        Assert.Equal(type.Id, room.RoomTypeId);
        Assert.Equal(2000m, room.BasePrice); Assert.Equal(2, room.BaseGuestCount); Assert.Equal(150m, room.ExtraGuestPrice);
        Assert.True(room.PriceIncludesBreakfast); Assert.Equal(25m, room.BreakfastPricePerPersonPerNight);

        // Tipten çıkarılan oda kayıtlı fiyatını korur (formdaki değer yazılmaz); sonra Fiyatlar sayfasında kendi satırıyla değişir.
        form = (await service.LoadAsync(free.Id))!; form.RoomTypeId = null; form.BasePrice = 950;
        Assert.True((await service.SaveAsync(form, false)).Success);
        db.ChangeTracker.Clear();
        Assert.Equal(2000m, (await db.Rooms.SingleAsync(r => r.Id == free.Id)).BasePrice);
    }

    [Fact]
    public async Task NewRoomWithATypeTakesTypePricesWithoutCopyingTheRetiredBreakfastFee()
    {
        await using var db = Db(); var (type, _, _) = await SeedAsync(db); var service = Form(db);
        var form = new RoomListDto { RoomCode = "102", Name = "Meşe", Capacity = 4, IsActive = true, RoomTypeId = type.Id, Options = new() { EditExtras = true } };
        Tamper(form);
        var created = await service.SaveAsync(form, true);
        Assert.True(created.Success, created.Error);
        var room = await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == created.RoomId);
        Assert.Equal(2000m, room.BasePrice); Assert.Equal(2, room.BaseGuestCount); Assert.Equal(150m, room.ExtraGuestPrice);
        Assert.True(room.PriceIncludesBreakfast); Assert.Equal(0m, room.BreakfastPricePerPersonPerNight);

        // Odası olmayan tip: temel fiyat tipten; emekli kahvaltı tutarı formda yok.
        var empty = new RoomType { Name = "Villa", Capacity = 6, BaseGuestCount = 4, BasePrice = 5000, ExtraGuestPrice = 300 };
        db.RoomTypes.Add(empty); await db.SaveChangesAsync();
        form = new RoomListDto { RoomCode = "301", Name = "Villa 1", Capacity = 6, BaseGuestCount = 2, BasePrice = 1, IsActive = true,
            RoomTypeId = empty.Id, Options = new() { EditExtras = true } };
        created = await service.SaveAsync(form, true);
        Assert.True(created.Success, created.Error);
        room = await db.Rooms.AsNoTracking().SingleAsync(r => r.Id == created.RoomId);
        Assert.Equal(5000m, room.BasePrice); Assert.Equal(4, room.BaseGuestCount); Assert.Equal(0m, room.BreakfastPricePerPersonPerNight);
    }

    [Fact]
    public async Task TypePriceAlwaysReachesEveryRoomWhileOtherFieldsKeepTheApplyToAllSwitch()
    {
        await using var db = Db(); var (type, typed, free) = await SeedAsync(db);
        // İkinci oda: fiyatı ve yatak düzeni tipten farklı girilmiş.
        db.Rooms.Add(new Room { RoomCode = "102", Name = "Meşe", Capacity = 4, BaseGuestCount = 2, BasePrice = 2500, ExtraGuestPrice = 175,
            BreakfastPricePerPersonPerNight = 45, BedLayout = "Özel yatak", RoomTypeId = type.Id, IsActive = true });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var service = Types(db);

        var edit = (await service.GetForEditAsync(type.Id))!;
        Assert.Null(typeof(RoomTypeEditDto).GetProperty("BreakfastPricePerPersonPerNight"));
        edit.BasePrice = 2200; edit.ExtraGuestPrice = 160; edit.PriceIncludesBreakfast = false; edit.BedLayout = "Çift kişilik";
        edit.RoomIds.Add(free.Id); // Yeni eklenen oda da fiyatı alır.
        var saved = await service.SaveAsync(edit, false);
        Assert.True(saved.Success, saved.Error);
        db.ChangeTracker.Clear();
        var rooms = await db.Rooms.OrderBy(r => r.RoomCode).ToListAsync();
        Assert.All(rooms, r =>
        {
            Assert.Equal(type.Id, r.RoomTypeId);
            Assert.Equal(2200m, r.BasePrice); Assert.Equal(160m, r.ExtraGuestPrice); Assert.Equal(2, r.BaseGuestCount); Assert.False(r.PriceIncludesBreakfast);
        });
        // Kahvaltı ücreti boş bırakıldı: odalarınki değişmedi.
        Assert.Equal(new[] { 40m, 45m, 25m }, rooms.Select(r => r.BreakfastPricePerPersonPerNight));
        // Fiyat dışı alan: yalnız eski tip değerini taşıyan oda değişir; farklı girilmiş oda korunur ve raporlanır.
        Assert.Equal("Çift kişilik", rooms.Single(r => r.Id == typed.Id).BedLayout);
        Assert.Equal("Özel yatak", rooms.Single(r => r.RoomCode == "102").BedLayout);
        Assert.Null(rooms.Single(r => r.Id == free.Id).BedLayout);
        Assert.Equal(new[] { "Meşe (102)" }, saved.KeptRooms);

        // Tümüne uygula fiyat dışı alanları değiştirir; emekli kahvaltı kolonuna dokunmaz.
        edit = (await service.GetForEditAsync(type.Id))!;
        saved = await service.SaveAsync(edit, true);
        Assert.True(saved.Success, saved.Error);
        db.ChangeTracker.Clear();
        rooms = await db.Rooms.ToListAsync();
        Assert.Equal(new[] { 40m, 45m, 25m }, rooms.OrderBy(r => r.RoomCode).Select(r => r.BreakfastPricePerPersonPerNight));
        Assert.All(rooms, r => Assert.Equal("Çift kişilik", r.BedLayout));
        edit = (await service.GetForEditAsync(type.Id))!;
        Assert.Null(typeof(RoomTypeOptionDto).GetProperty("BreakfastPricePerPersonPerNight"));
    }

    [Fact]
    public async Task StandardGuestsAboveARoomsOwnCapacityRefusesTheWholeSave()
    {
        await using var db = Db(); var (type, _, _) = await SeedAsync(db);
        db.Rooms.Add(new Room { RoomCode = "102", Name = "Küçük", Capacity = 2, BaseGuestCount = 2, BasePrice = 2000, ExtraGuestPrice = 150,
            PriceIncludesBreakfast = true, RoomTypeId = type.Id, IsActive = true });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var service = Types(db);
        var edit = (await service.GetForEditAsync(type.Id))!;
        edit.BaseGuestCount = 3; edit.BasePrice = 2400;
        var refused = await service.SaveAsync(edit, false);
        Assert.False(refused.Success);
        Assert.Contains("Küçük (102) kapasitesi 2", refused.Error);
        db.ChangeTracker.Clear();
        Assert.All(await db.Rooms.Where(r => r.RoomTypeId == type.Id).ToListAsync(), r => { Assert.Equal(2000m, r.BasePrice); Assert.Equal(2, r.BaseGuestCount); });
        Assert.Equal(2000m, (await db.RoomTypes.SingleAsync()).BasePrice);

        // Kapasite de hepsine uygulanınca kayıt geçer.
        var saved = await service.SaveAsync(edit, true);
        Assert.True(saved.Success, saved.Error);
        db.ChangeTracker.Clear();
        Assert.All(await db.Rooms.Where(r => r.RoomTypeId == type.Id).ToListAsync(), r => { Assert.Equal(2400m, r.BasePrice); Assert.Equal(3, r.BaseGuestCount); Assert.Equal(4, r.Capacity); });

        // Tipte de standart kişi kapasiteyi aşamaz.
        edit = (await service.GetForEditAsync(type.Id))!; edit.Capacity = 2; edit.BaseGuestCount = 3;
        Assert.Equal("Standart kişi sayısı kapasiteden büyük olamaz.", (await service.SaveAsync(edit, true)).Error);
    }

    // ===== Menü ve görünüm kaynakları =====

    [Fact]
    public void PriceMenuGroupHasTheSinglePricesPageAndRoomTypesOnlyOnce()
    {
        var groups = AdminMenu.Build(_ => true, true, true, true, true, true, true, true);
        var prices = groups.Single(g => g.Id == "Prices");
        Assert.Equal("Fiyatlar", prices.Label);
        Assert.Equal(new[] { ("Prices", "Fiyatlar", "/Admin/Prices") }, prices.Items.Select(i => (i.Key, i.Label, i.Url)));
        Assert.Single(groups.SelectMany(g => g.Items), i => i.Url == "/Admin/RoomType");
        Assert.Contains(groups.Single(g => g.Id == "Rooms").Items, i => i.Key == "RoomTypes" && i.Label == "Oda tipleri");
        Assert.DoesNotContain(groups.Single(g => g.Id == "Rooms").Items, i => i.Key is "Pricing" or "RatePlan");

        // Rol kapsamı: sayfa oda ya da fiyat izniyle açılır (bölümler kendi iznine göre görünür).
        string[] Keys(params string[] granted) => AdminMenu.Build(granted.Contains, false, false, true, false, false, false, false)
            .Where(g => g.Id == "Prices").SelectMany(g => g.Items).Select(i => i.Key).ToArray();
        Assert.Equal(new[] { "Prices" }, Keys("rooms.view"));
        Assert.Equal(new[] { "Prices" }, Keys("pricing.view"));
        Assert.Empty(Keys("calendar.view"));
        Assert.DoesNotContain(AdminMenu.Build(StaffAccess.Permissions.Contains, false, false, true, true, true, true, true, isStaff: true), g => g.Id == "Prices");
    }

    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string View(params string[] parts) => File.ReadAllText(Path.Combine([Web, "Views", .. parts]));

    [Fact]
    public void PricesPageStartsWithTheFlowSentenceAndOldPagesAreGone()
    {
        var text = View("Admin", "Prices", "Index.cshtml");
        Assert.Contains("ViewData[\"Title\"] = \"Fiyatlar\";", text);
        Assert.Contains("<h1 class=\"admin-page-title\">Fiyatlar</h1>", text);
        // Başlığın hemen altında hesap sırası tek cümle; bölümlere bağlantı.
        Assert.Matches(new Regex(@"</h1>\s*<p class=""prices-flow"" data-price-flow>"), text);
        foreach (var part in new[] { "Misafir fiyatı:", "gecelik fiyat", "o tarihte sezon varsa sezon fiyatı", "seçilen seçeneğin farkı", "href=\"#gecelik\"", "href=\"#sezonlar\"", "href=\"#secenekler\"" })
            Assert.Contains(part, text);
        // Eski sayfalar ve ortak cümle parçası kaldırıldı (adresler yönlenir).
        foreach (var gone in new[] { Path.Combine("Shared", "_PriceFlow.cshtml"), Path.Combine("Admin", "RoomManagement", "Pricing.cshtml"), Path.Combine("Admin", "RatePlan", "Index.cshtml") })
            Assert.False(File.Exists(Path.Combine(Web, "Views", gone)), gone);
        Assert.DoesNotContain("_PriceFlow", View("Admin", "RoomType", "Index.cshtml"));
    }

    [Fact]
    public void NewPriceViewsAddNoInlineStyleScriptOrHandlers()
    {
        var inline = new Regex(@"\sstyle\s*=|\son[a-z]+\s*=|<script(?![^>]*\bsrc=)|<style", RegexOptions.IgnoreCase);
        var prices = Directory.GetFiles(Path.Combine(Web, "Views", "Admin", "Prices"), "*.cshtml");
        Assert.True(prices.Length >= 9);
        foreach (var view in prices.Select(File.ReadAllText).Append(View("Admin", "RoomManagement", "_RoomPrice.cshtml")).Append(View("Admin", "RoomType", "Edit.cshtml")))
            Assert.DoesNotMatch(inline, view);
        // Sahibine "RatePlan", "ARI" ya da "Channex" gösterilmez (yorumlar hariç görünür metin).
        foreach (var file in prices)
        {
            var visible = Regex.Replace(File.ReadAllText(file), @"@\*.*?\*@", "", RegexOptions.Singleline);
            visible = Regex.Replace(visible, @"<[^>]+>", " ");
            Assert.DoesNotMatch(new Regex(@"\bChannex\b|\bARI\b"), visible);
        }
        var room = View("Admin", "RoomManagement", "_RoomPrice.cshtml");
        Assert.Contains("MoneyFormat.N2(", room);
        Assert.Contains("/Admin/Prices#gecelik", room);
        Assert.DoesNotContain("#rty-sec-price", room);
        Assert.Contains("Bu odanın oda tipi yok; başlangıç fiyatını girin.", room);
        Assert.DoesNotContain("BreakfastPricePerPersonPerNight", room);
        // Oda formlarında fiyat kutuları yalnız ortak bölümde (çift ad bağlama hatası verir).
        foreach (var page in new[] { "Create.cshtml", "Edit.cshtml", "_HeritageDetails.cshtml" })
        {
            var text = View("Admin", "RoomManagement", page);
            foreach (var field in new[] { "BasePrice\"", "BaseGuestCount\"", "ExtraGuestPrice\"", "PriceIncludesBreakfast\"" })
                Assert.DoesNotContain("asp-for=\"" + field, text);
        }
    }

    // Menüdeki ad ile sayfanın h1'i ve sekme başlığı birebir aynı (23.11.2026: tek sayfa "Fiyatlar").
    [Fact]
    public void PriceMenuLabelsAreThePageTitles()
    {
        var item = Assert.Single(AdminMenu.Build(_ => true, true, true, true, true, true, true, true).Single(g => g.Id == "Prices").Items);
        Assert.Equal("/Admin/Prices", item.Url);
        var text = View("Admin", "Prices", "Index.cshtml");
        Assert.Contains($"ViewData[\"Title\"] = \"{item.Label}\";", text);
        Assert.Contains($"<h1 class=\"admin-page-title\">{item.Label}</h1>", text);
        Assert.DoesNotContain("baz fiyat", string.Concat(Directory.GetFiles(Path.Combine(Web, "Views", "Admin", "Prices")).Select(File.ReadAllText)), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<span>Oda tipleri</span>", View("Admin", "RoomType", "Edit.cshtml"));
        Assert.Contains("<h1 class=\"admin-page-title\">Oda tipleri</h1>", View("Admin", "RoomType", "Index.cshtml"));
        Assert.Contains("<a href=\"/Admin/RoomType\">Oda tipleri</a>", View("Admin", "RoomManagement", "_RoomTypeChoice.cshtml"));
    }

    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null; public string? UserId => null;
    }
}
