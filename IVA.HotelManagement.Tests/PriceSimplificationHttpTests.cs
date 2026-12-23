using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 1. aşama; 23.11.2026 Fiyatlar sayfası (/Admin/Prices), gerçek HTTP hattında (PostgreSQL):
// fiyat tek yerde değişir. Oda ve oda tipi formunda kayıtlı fiyat yalnız okunur satırdır ("Fiyatlar'da değiştir"); kurcalanmış
// ya da fiyat alanı olmayan oda/tip formu fiyatı değiştirmez ve sıfırlamaz. Gecelik fiyat tablosunda tip satırı tipin bütün
// odalarına yazılır, biri hatalıysa hiçbiri yazılmaz; başka otelin tipi/odası reddedilir. Misafirin /Room/StayQuote toplamı
// yalnız gerçek fiyat değişince değişir. Eski adresler yönlenir; Staff giremez.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PriceIsEditedOnlyOnTheRoomTypeAndTypedRoomFormsCannotOverwriteIt()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "price-one-place");
        var b = await HotelAsync(host, "price-one-other");
        int typeId, typedId, secondId, foreignType;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var type = new RoomType { Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 1500, ExtraGuestPrice = 100, PriceIncludesBreakfast = true };
            db.Add(type); await db.SaveChangesAsync(); typeId = type.Id;
            var typed = new Room { Name = "Çınar", RoomCode = "102", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1500,
                ExtraGuestPrice = 100, PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 45, RoomTypeId = typeId };
            var second = new Room { Name = "Meşe", RoomCode = "103", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1500,
                ExtraGuestPrice = 100, PriceIncludesBreakfast = true, BreakfastPricePerPersonPerNight = 45, RoomTypeId = typeId };
            db.Rooms.AddRange(typed, second); await db.SaveChangesAsync(); typedId = typed.Id; secondId = second.Id;
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var type = new RoomType { Name = "Yabancı", Capacity = 2, BaseGuestCount = 2, BasePrice = 900 };
            db.Add(type); await db.SaveChangesAsync(); foreignType = type.Id;
            db.Rooms.Add(new Room { Name = "B oda", RoomCode = "901", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 900, RoomTypeId = type.Id });
            await db.SaveChangesAsync();
        }
        async Task<List<Room>> RoomsAsync(Guid tenant)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
            return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Rooms.AsNoTracking().OrderBy(r => r.RoomCode).ToListAsync();
        }
        async Task<RoomType> TypeAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomTypes.AsNoTracking().SingleAsync(t => t.Id == typeId);
        }
        void AssertTypedPrices(IEnumerable<Room> rooms, decimal price, decimal extra, decimal breakfast) => Assert.All(rooms.Where(r => r.RoomTypeId == typeId), r =>
        {
            Assert.Equal((price, 2, extra, true, breakfast), (r.BasePrice, r.BaseGuestCount, r.ExtraGuestPrice, r.PriceIncludesBreakfast, r.BreakfastPricePerPersonPerNight));
        });
        var foreignBefore = JsonSerializer.Serialize((await RoomsAsync(b.Id)).Select(r => new { r.Id, r.BasePrice, r.BaseGuestCount, r.ExtraGuestPrice }));

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var guest = host.Client(a.Host);
        string Iso(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        async Task<decimal> GuestTotalAsync()
        {
            using var quote = JsonDocument.Parse(await guest.GetStringAsync(
                $"/Room/StayQuote?roomId={typedId}&checkIn={Iso(Day)}&checkOut={Iso(Day.AddDays(2))}&guests=2"));
            Assert.True(quote.RootElement.GetProperty("success").GetBoolean(), quote.RootElement.ToString());
            return quote.RootElement.GetProperty("total").GetDecimal();
        }
        Assert.Equal(3000m, await GuestTotalAsync());

        // Tipli oda: tek satır "Fiyatı: Bungalov tipi, 1.500,00 ₺/gece" ve Fiyatlar bağlantısı; fiyat alanı yok (yalnız gizli kayıtlı değer).
        var typedEdit = $"/Admin/RoomManagement/Edit/{typedId}";
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, typedEdit));
        Assert.Contains("<p class=\"room-price-line\" data-room-price-line>Fiyatı: Bungalov tipi, 1.500,00 ₺/gece</p>", page);
        Assert.Contains("href=\"/Admin/Prices#gecelik\"", page);
        Assert.Contains("Fiyatlar'da değiştir", page);
        Assert.Contains("data-room-price-mode=\"view\"", page);
        Assert.Single(Regex.Matches(page, "name=\"BasePrice\""));
        Assert.Contains("<input type=\"hidden\" name=\"BasePrice\" value=\"1500\" />", page);
        Assert.DoesNotContain("data-room-type-from-room", page);

        var version = IsolatedSaasHost.Input(page, "Options.Version");
        var tampered = new Dictionary<string, string>
        {
            ["Id"] = typedId.ToString(), ["RoomCode"] = "102", ["Name"] = "Çınar Süit", ["RoomTypeId"] = typeId.ToString(),
            ["Capacity"] = "4", ["BaseGuestCount"] = "1", ["BasePrice"] = "1", ["ExtraGuestPrice"] = "999",
            ["BreakfastPricePerPersonPerNight"] = "777", ["PriceIncludesBreakfast"] = "false", ["IsActive"] = "true", ["Options.Version"] = version
        };
        using (var saved = await IsolatedSaasHost.PostAsync(owner, typedEdit, typedEdit, tampered))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
        var rooms = await RoomsAsync(a.Id);
        Assert.Equal("Çınar Süit", rooms.Single(r => r.Id == typedId).Name);
        AssertTypedPrices(rooms, 1500, 100, 45);

        // Tipsiz oda: kendi değerleri tek satırda; fiyat burada da değişmez (Fiyatlar'da tipsiz oda satırı). Tip oluşturma düğmesi kalır.
        var freeEdit = $"/Admin/RoomManagement/Edit/{a.Room}";
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, freeEdit));
        Assert.Contains("Fiyatı: 1.000,00 ₺/gece · 2 kişi dahil · ek kişi 0,00 ₺", page);
        Assert.Contains("Bu oda için oda tipi oluştur", page);
        var free = new Dictionary<string, string>
        {
            ["Id"] = a.Room.ToString(), ["RoomCode"] = "101", ["Name"] = "Defne", ["Capacity"] = "3", ["BaseGuestCount"] = "1",
            ["BasePrice"] = "1250.50", ["ExtraGuestPrice"] = "75", ["BreakfastPricePerPersonPerNight"] = "30", ["IsActive"] = "true",
            ["Options.Version"] = IsolatedSaasHost.Input(page, "Options.Version")
        };
        using (var saved = await IsolatedSaasHost.PostAsync(owner, freeEdit, freeEdit, free))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
        var freeRoom = (await RoomsAsync(a.Id)).Single(r => r.Id == a.Room);
        Assert.Equal(("Defne", 3), (freeRoom.Name, freeRoom.Capacity));
        Assert.Equal((1000m, 2, 0m), (freeRoom.BasePrice, freeRoom.BaseGuestCount, freeRoom.ExtraGuestPrice));

        // Oda tipi formu: kayıtlı tipte fiyat alanı yok, özet + bağlantı. Kurcalanmış ya da fiyatsız kayıt fiyatı değiştirmez/sıfırlamaz.
        var typeEdit = $"/Admin/RoomType/Edit/{typeId}";
        var typePage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, typeEdit));
        Assert.DoesNotContain("name=\"BasePrice\"", typePage);
        Assert.DoesNotContain("name=\"ExtraGuestPrice\"", typePage);
        Assert.Contains("<p class=\"rty-price-summary\" data-rty-price-summary>Gecelik 1.500,00 ₺ · 2 kişi dahil · ek kişi 100,00 ₺ · kahvaltı dahil</p>", typePage);
        Assert.Contains("<a href=\"/Admin/Prices#gecelik\" class=\"btn btn-admin-outline rty-price-link\">", typePage);
        foreach (var (sortOrder, priceFields) in new[]
                 {
                     ("3", new Dictionary<string, string> { ["BasePrice"] = "1", ["ExtraGuestPrice"] = "0", ["BaseGuestCount"] = "1",
                         ["BreakfastPricePerPersonPerNight"] = "0", ["PriceIncludesBreakfast"] = "false" }),
                     ("4", new Dictionary<string, string>()),
                     ("5", new Dictionary<string, string> { ["BasePrice"] = "abc" })
                 })
        {
            var typeForm = new List<KeyValuePair<string, string>>
            {
                new("Id", typeId.ToString()), new("Name", "Bungalov"), new("SortOrder", sortOrder), new("Capacity", "4"), new("MaxChildren", "0"),
                new("RoomIds", typedId.ToString()), new("RoomIds", secondId.ToString()),
                new("__RequestVerificationToken", IsolatedSaasHost.Input(typePage, "__RequestVerificationToken"))
            };
            typeForm.AddRange(priceFields);
            using var content = new FormUrlEncodedContent(typeForm);
            using var saved = await owner.PostAsync("/Admin/RoomType/Save", content);
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal(typeEdit, saved.Headers.Location?.OriginalString);
            var stored = await TypeAsync();
            Assert.Equal(int.Parse(sortOrder, CultureInfo.InvariantCulture), stored.SortOrder);
            Assert.Equal((1500m, 2, 100m, true), (stored.BasePrice, stored.BaseGuestCount, stored.ExtraGuestPrice, stored.PriceIncludesBreakfast));
            AssertTypedPrices(await RoomsAsync(a.Id), 1500, 100, 45);
        }
        Assert.Equal(3000m, await GuestTotalAsync());   // misafir fiyatı değişmedi

        // Fiyatlar sayfası: başlık, menü, hesap cümlesi, gecelik tablo (tip satırı + tipsiz oda satırı).
        const string prices = "/Admin/Prices";
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, prices));
        Assert.Contains("<h1 class=\"admin-page-title\">Fiyatlar</h1>", page);
        Assert.Contains("<title>Fiyatlar", page);
        Assert.Matches(new Regex("<a href=\"/Admin/Prices\" class=\"sidebar-sublink active\"\\s+aria-current=\"page\">\\s*<i class=\"bi [^\"]+\" aria-hidden=\"true\"></i><span>Fiyatlar</span>"), page);
        var flow = Regex.Match(page, "<p class=\"prices-flow\" data-price-flow>(.*?)</p>", RegexOptions.Singleline).Value;
        Assert.Equal("Misafir fiyatı: gecelik fiyat → o tarihte sezon varsa sezon fiyatı → seçilen seçeneğin farkı.",
            Regex.Replace(Regex.Replace(flow, "<[^>]+>", " "), "\\s+", " ").Replace(" .", ".").Trim());
        foreach (var anchor in new[] { "#gecelik", "#sezonlar", "#secenekler" }) Assert.Contains($"href=\"{anchor}\"", flow);
        Assert.Contains($"data-nightly-row=\"t{typeId}\"", page);
        Assert.Contains($"data-nightly-row=\"r{a.Room}\"", page);
        Assert.Contains("(2 oda)", page);
        Assert.DoesNotContain($"data-nightly-row=\"r{typedId}\"", page);
        Assert.DoesNotContain("Yabancı", page);

        Dictionary<string, string> Nightly(string typePrice, string roomPrice) => new()
        {
            ["rows[0].TypeId"] = typeId.ToString(), ["rows[0].BasePrice"] = typePrice, ["rows[0].BaseGuestCount"] = "2",
            ["rows[0].ExtraGuestPrice"] = "120", ["rows[0].PriceIncludesBreakfast"] = "true", ["rows[0].BreakfastPricePerPersonPerNight"] = "50",
            ["rows[1].RoomId"] = a.Room.ToString(), ["rows[1].BasePrice"] = roomPrice, ["rows[1].BaseGuestCount"] = "2",
            ["rows[1].ExtraGuestPrice"] = "0", ["rows[1].PriceIncludesBreakfast"] = "true"
        };
        // Hatalı satır: alanın yanında hata, girilenler formda; diğer satır da yazılmaz.
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, prices, $"{prices}/Nightly", Nightly("0", "1100")))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("<span class=\"field-error\">Gecelik fiyat 0'dan büyük olmalı.</span>", html);
            Assert.Contains("name=\"rows[1].BasePrice\" type=\"number\" min=\"0.01\" step=\"0.01\" inputmode=\"decimal\" required value=\"1100\"", html);
            Assert.Contains("data-partial-page=\"prices\"", html);
        }
        // Başka otelin tipi ya da odası: reddedilir, hiçbir satır yazılmaz.
        var foreignRow = Nightly("1800", "1100"); foreignRow["rows[0].TypeId"] = foreignType.ToString();
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, prices, $"{prices}/Nightly", foreignRow))
            Assert.Contains("Oda tipi bulunamadı. Sayfayı yenileyin.", WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync()));
        var foreignRoom = Nightly("1800", "1100"); foreignRoom["rows[1].RoomId"] = (await RoomsAsync(b.Id)).First().Id.ToString();
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, prices, $"{prices}/Nightly", foreignRoom))
            Assert.Contains("Oda bulunamadı. Sayfayı yenileyin.", WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync()));
        rooms = await RoomsAsync(a.Id);
        AssertTypedPrices(rooms, 1500, 100, 45);
        Assert.Equal(1000m, rooms.Single(r => r.Id == a.Room).BasePrice);
        Assert.Equal(foreignBefore, JsonSerializer.Serialize((await RoomsAsync(b.Id)).Select(r => new { r.Id, r.BasePrice, r.BaseGuestCount, r.ExtraGuestPrice })));

        // Kayıt: tipin fiyatı tipin bütün odalarına, tipsiz odanınki kendisine; misafir toplamı yeni fiyatla.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, prices, $"{prices}/Nightly", Nightly("1800", "1100")))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.Equal("/Admin/Prices#gecelik", saved.Headers.Location!.OriginalString);
        }
        rooms = await RoomsAsync(a.Id);
        AssertTypedPrices(rooms, 1800, 120, 45);
        Assert.Equal((1800m, 120m), ((await TypeAsync()).BasePrice, (await TypeAsync()).ExtraGuestPrice));
        freeRoom = rooms.Single(r => r.Id == a.Room);
        Assert.Equal((1100m, 2, 0m, true), (freeRoom.BasePrice, freeRoom.BaseGuestCount, freeRoom.ExtraGuestPrice, freeRoom.PriceIncludesBreakfast));
        page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, prices));
        Assert.Equal([("success", "Gecelik fiyatlar kaydedildi; 3 odanın fiyatı güncellendi.")], ToastNotificationTests.Toasts(page));
        Assert.Equal(3600m, await GuestTotalAsync());

        // Yeni seçenek formu: "Ne sunuyorsunuz?" kartları. Bütün odaların Standart fiyatı artık kahvaltı dahil: "Kahvaltılı" kartı
        // gösterilmez (aynı öğünün pahalı kopyası misafire sunulmaz). "Rezervasyon sitelerinde sat" işaretsiz.
        var create = page[page.IndexOf("id=\"ratePlanCreate\"", StringComparison.Ordinal)..];
        create = create[..create.IndexOf("</form>", StringComparison.Ordinal)];
        foreach (var offer in new[] { "nonrefundable", "halfboard", "custom" }) Assert.Contains($"data-rate-plan-preset=\"{offer}\"", create);
        Assert.DoesNotContain("data-rate-plan-preset=\"breakfast\"", create);
        Assert.DoesNotMatch(new Regex("name=\"SellOnChannels\"[^>]*checked"), create);
        Assert.Contains("1.800,00 ₺ yerine 1.620,00 ₺", create);       // varsayılan: %10 ucuz
        Assert.Contains("/js/pages/admin-rate-plan-presets.js", page);

        // Eski adresler yönlenir.
        foreach (var (old, target) in new[] { ("/Admin/RoomManagement/Pricing", "/Admin/Prices#sezonlar"), ("/Admin/RatePlan", "/Admin/Prices#secenekler"),
                     ("/Admin/RatePlan/Index", "/Admin/Prices#secenekler") })
        {
            using var moved = await owner.GetAsync(old);
            Assert.Equal(HttpStatusCode.Redirect, moved.StatusCode);
            Assert.Equal(target, moved.Headers.Location!.OriginalString);
        }

        // Ön büro (Staff) sayfaya giremez ve kaydedemez. (Yönetici izin kapsamı — rooms.* / pricing.* — PricesPageTests'te.)
        void AssertDenied(HttpResponseMessage response)
        { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("AccessDenied", response.Headers.Location!.OriginalString); }
        var nightly = Nightly("1", "1"); nightly["__RequestVerificationToken"] = IsolatedSaasHost.Input(page, "__RequestVerificationToken");
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync(prices)) AssertDenied(denied);
        using (var denied = await owner.PostAsync($"{prices}/Nightly", new FormUrlEncodedContent(nightly))) AssertDenied(denied);
        AssertTypedPrices(await RoomsAsync(a.Id), 1800, 120, 45);
    }
}
