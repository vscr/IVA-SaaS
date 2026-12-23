using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — fiyat sadeleştirme 2. aşama; 23.11.2026 Fiyatlar sayfasının "Sezonlar" bölümü, gerçek HTTP hattında (PostgreSQL,
// kısıtlı veritabanı rolü): sezon bir kez tanımlanır (ad, başlangıç, bitiş), her oda tipine / tipsiz odaya ayrı fiyat; boş satıra
// sezon yazılmaz. Tip satırı tipin bütün odalarına yazar; kayıtlar oda başına RoomPricing olarak kalır ve sayfada ad + tarihle tek
// kart olarak gruplanır. Başka otelin tipi ya da kaydı reddedilir, hiçbir satır yazılmaz. Düzenleme kartın kayıtlarının yerine
// yazar; çakışmada "bu sezon geçerli olsun" kutusu; "odalarda farklı" uyarısı; kart silinince yalnız bu otelin kayıtları gider.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SeasonAndCalendarSelectsByRoomTypeAndListsSeasonsPerType()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "season-type-a");
        var b = await HotelAsync(host, "season-type-b");
        const string page = "/Admin/Prices";
        const string season = "/Admin/Prices/Season";

        async Task<(int Type, int R1, int R2, int Suite, int R3)> SeedTypeAsync(Guid tenant, string prefix)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var type = new RoomType { Name = "Bungalov", Capacity = 4, BaseGuestCount = 2, BasePrice = 2000 };
            var suite = new RoomType { Name = "Aile suiti", Capacity = 5, BaseGuestCount = 2, BasePrice = 3000 };
            db.AddRange(type, suite); await db.SaveChangesAsync();
            var r1 = new Room { Name = prefix + " Çınar", RoomCode = "201", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 2000, RoomTypeId = type.Id };
            var r2 = new Room { Name = prefix + " Meşe", RoomCode = "202", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 2000, RoomTypeId = type.Id };
            var r3 = new Room { Name = prefix + " Aile", RoomCode = "301", IsActive = true, Capacity = 5, BaseGuestCount = 2, BasePrice = 3000, RoomTypeId = suite.Id };
            db.Rooms.AddRange(r1, r2, r3); await db.SaveChangesAsync();
            return (type.Id, r1.Id, r2.Id, suite.Id, r3.Id);
        }
        var own = await SeedTypeAsync(a.Id, "A");
        var foreign = await SeedTypeAsync(b.Id, "B");
        int foreignPricing;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var p = new RoomPricing { RoomId = foreign.R1, StartDate = Day, EndDate = Day, Price = 777, SeasonName = "Bayram" };
            db.RoomPricings.Add(p); await db.SaveChangesAsync(); foreignPricing = p.Id;
        }

        List<RoomPricing> pricingsA = [], pricingsB = [];
        async Task ReadAsync()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            pricingsA = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomPricings.AsNoTracking()
                .OrderBy(p => p.RoomId).ThenBy(p => p.StartDate).ToListAsync();
            await using var other = host.Services.CreateAsyncScope();
            pricingsB = await other.ServiceProvider.GetRequiredService<ApplicationDbContext>().RoomPricings.IgnoreQueryFilters().AsNoTracking()
                .Where(p => p.TenantId == b.Id).ToListAsync();
        }
        void AssertForeignUntouched()
        {
            var only = Assert.Single(pricingsB);
            Assert.Equal((foreignPricing, foreign.R1, 777m, "Bayram"), (only.Id, only.RoomId, only.Price, only.SeasonName));
        }

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        // Boş durum ve form: her tip ve tipsiz oda bir fiyat satırı (tipin odaları tek tek yok); başka otelin tipi yok.
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        Assert.Contains("data-season-empty", html);
        Assert.Contains("İlk sezonu ekleyin", html);
        var form = html[html.IndexOf("id=\"sezonYeni\"", StringComparison.Ordinal)..html.IndexOf("id=\"kisitlar\"", StringComparison.Ordinal)];
        Assert.Contains("action=\"/Admin/Prices/Season\"", form);
        foreach (var key in new[] { $"t{own.Type}", $"t{own.Suite}", $"r{a.Room}" })
            Assert.Contains($"value=\"{key}\"", form);
        Assert.Equal(3, Regex.Matches(form, "name=\"Prices\\[\\d+\\]\\.Key\"").Count);
        Assert.DoesNotContain($"value=\"r{own.R1}\"", form);
        Assert.DoesNotContain($"value=\"t{foreign.Type}\"", html);
        // Boş kutunun anlamı kutuda (kesilen ipucu) değil, fiyatların üstünde tek satır; kutular bu satıra bağlı.
        Assert.DoesNotContain("placeholder=\"boş", form);
        Assert.Contains("Boş bırakılan tipte gecelik fiyat geçerli.", form);
        Assert.Equal(3, Regex.Matches(form, "aria-describedby=\"sn-blank\"").Count);

        Dictionary<string, string> Season(string formKey, string name, int startDays, int endDays, params (string Key, string Price)[] prices)
        {
            var dict = new Dictionary<string, string>
            {
                ["FormKey"] = formKey, ["Name"] = name,
                ["StartDate"] = Day.AddDays(startDays).ToString("yyyy-MM-dd"), ["EndDate"] = Day.AddDays(endDays).ToString("yyyy-MM-dd")
            };
            for (var i = 0; i < prices.Length; i++) { dict[$"Prices[{i}].Key"] = prices[i].Key; dict[$"Prices[{i}].Price"] = prices[i].Price; }
            return dict;
        }
        async Task<string> RejectedAsync(Dictionary<string, string> data)
        {
            using var response = await IsolatedSaasHost.PostAsync(owner, page, season, data);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }

        // Başka otelin tipi (tek başına ya da kendi tipiyle birlikte): kaydedilmez, açık ileti, hiçbir satır yazılmaz.
        Assert.Contains("Seçilen oda tipi ya da oda bulunamadı. Sayfayı yenileyin.",
            await RejectedAsync(Season("new", "Bayram", 0, 2, ($"t{foreign.Type}", "2500"))));
        Assert.Contains("Seçilen oda tipi ya da oda bulunamadı. Sayfayı yenileyin.",
            await RejectedAsync(Season("new", "Bayram", 0, 2, ($"t{own.Type}", "2500"), ($"r{foreign.R3}", "2600"))));
        // Alan hataları alanın yanında; girilenler formda kalır.
        var rejected = await RejectedAsync(Season("new", "", 2, 0, ($"t{own.Type}", "2500")));
        Assert.Contains("Sezona bir ad verin (ör. Yaz).", rejected);
        Assert.Contains("Bitiş tarihi başlangıçtan önce olamaz.", rejected);
        Assert.Contains("value=\"2500\"", rejected);
        Assert.Matches("<details class=\"season-new-panel\" open=\"open\">", rejected);
        Assert.Contains("En az bir satıra sezon fiyatı girin.", await RejectedAsync(Season("new", "Bayram", 0, 2, ($"t{own.Type}", ""), ($"r{a.Room}", ""))));
        await ReadAsync();
        Assert.Empty(pricingsA);
        AssertForeignUntouched();

        // Bir form, iki tip: Bungalov'un iki odasına 2.500, Aile suiti'nin odasına 3.500; boş bırakılan tipsiz odaya yazılmaz.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, page, season,
                   Season("new", "Bayram", 0, 2, ($"t{own.Type}", "2500"), ($"t{own.Suite}", "3500"), ($"r{a.Room}", ""))))
        {
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
            Assert.Equal("/Admin/Prices#sezonlar", saved.Headers.Location!.OriginalString);
        }
        await ReadAsync();
        Assert.Equal(new[] { own.R1, own.R2, own.R3 }.Order(), pricingsA.Select(p => p.RoomId).Order());
        Assert.All(pricingsA, p => Assert.Equal(("Bayram", Day, Day.AddDays(2)), (p.SeasonName, p.StartDate.Date, p.EndDate.Date)));
        Assert.Equal(new[] { 2500m, 2500m, 3500m }, pricingsA.Select(p => p.Price).Order());
        AssertForeignUntouched();

        // Sayfada tek kart: ad, tarih, tip başına fiyat; kartın anahtarı kayıtların hepsi.
        string CardKey(Func<RoomPricing, bool> filter) => string.Join(",", pricingsA.Where(filter).Select(p => p.Id).Order());
        var bayram = CardKey(p => p.SeasonName == "Bayram");
        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        var list = html[html.IndexOf("id=\"sezonListe\"", StringComparison.Ordinal)..html.IndexOf("id=\"sezonYeni\"", StringComparison.Ordinal)];
        Assert.Single(Regex.Matches(list, "data-season-card=\""));
        Assert.Contains($"data-season-card=\"{bayram}\"", list);
        Assert.Contains("<strong class=\"season-name\">Bayram</strong>", list);
        Assert.Contains("Bungalov <strong>2.500,00 ₺</strong>", list);
        Assert.Contains("Aile suiti <strong>3.500,00 ₺</strong>", list);
        Assert.DoesNotContain("data-season-differs", list);
        Assert.Contains($"name=\"FormKey\" value=\"{bayram}\"", list);

        // Başka otelin kaydı ya da geçersiz anahtarla düzenleme: reddedilir, hiçbir şey değişmez.
        // Kart eşleşmediği için form açılamaz; uyarı listenin üstünde görünür.
        var lost = await RejectedAsync(Season($"{bayram},{foreignPricing}", "Bayram", 0, 2, ($"t{own.Type}", "1")));
        Assert.Contains("Düzenlenen sezon bulunamadı; başka bir işlemde değişmiş olabilir. Sayfayı yenileyin.", lost);
        Assert.Contains("data-season-lost", lost);
        Assert.Contains("Düzenlenen sezon bulunamadı. Sayfayı yenileyin.",
            await RejectedAsync(Season("abc", "Bayram", 0, 2, ($"t{own.Type}", "1"))));
        await ReadAsync();
        Assert.Equal(bayram, CardKey(_ => true));
        AssertForeignUntouched();

        // Düzenleme: kartın kayıtlarının yerine yazar; Aile suiti boş bırakılınca o tipte sezon kalmaz.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, page, season,
                   Season(bayram, "Bayram", 0, 2, ($"t{own.Type}", "2600"), ($"t{own.Suite}", ""), ($"r{a.Room}", ""))))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
        await ReadAsync();
        Assert.Equal(new[] { own.R1, own.R2 }, pricingsA.Select(p => p.RoomId));
        Assert.All(pricingsA, p => Assert.Equal((2600m, "Bayram"), (p.Price, p.SeasonName)));
        Assert.DoesNotContain(pricingsA, p => bayram.Split(',').Contains(p.Id.ToString()));
        AssertForeignUntouched();

        // Çakışma: başka sezonla kesişen yeni sezon önce kutuyla sorulur; işaretlenince çakışan günler yeni sezonun olur.
        var overlap = Season("new", "Yaz", 1, 3, ($"t{own.Type}", "2700"));
        rejected = await RejectedAsync(overlap);
        Assert.Contains("Bu tarihlerde başka bir sezon var.", rejected);
        Assert.Contains($"Bungalov: oda 201 için bu tarihlerde kayıtlı sezon var (Bayram {Day:dd.MM.yyyy}–{Day.AddDays(2):dd.MM.yyyy}).", rejected);
        Assert.Contains("name=\"ReplaceOverlaps\"", rejected);
        overlap["ReplaceOverlaps"] = "true";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, page, season, overlap))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await saved.Content.ReadAsStringAsync()));
        await ReadAsync();
        Assert.Equal(2, pricingsA.Count(p => p.Price == 2700 && p.StartDate.Date == Day.AddDays(1) && p.SeasonName == "Yaz"));
        Assert.All(pricingsA.Where(p => p.Price == 2600), p => Assert.Equal((Day, Day), (p.StartDate.Date, p.EndDate.Date)));

        // Yalnız bir odada olan sezon (ör. eski oda kaydı): kartta tek "Odalarda farklı" işareti ve fiyat-oda eşleştirmesi.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.RoomPricings.Add(new RoomPricing { RoomId = own.R1, StartDate = Day.AddDays(10), EndDate = Day.AddDays(11), Price = 3100, SeasonName = "Yılbaşı" });
            await db.SaveChangesAsync();
        }
        html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        list = html[html.IndexOf("id=\"sezonListe\"", StringComparison.Ordinal)..html.IndexOf("id=\"sezonYeni\"", StringComparison.Ordinal)];
        Assert.Equal(3, Regex.Matches(list, "data-season-card=\"").Count);
        Assert.Contains("data-season-differs", list);
        Assert.Contains("Odalarda farklı</span>", list);
        Assert.Matches(new Regex(@"Bungalov:</span>\s*<span class=""season-split-part""><strong>3\.100,00 ₺</strong> <span class=""season-rooms"">\(A Çınar\)</span>"), list);
        Assert.Contains("A Meşe: sezon yok", list);
        Assert.DoesNotContain("odasında yok", list);

        // Kartı silmek kartın bütün kayıtlarını siler; başka otelin kimliği silinmez.
        await ReadAsync();
        var yaz = CardKey(p => p.SeasonName == "Yaz");
        using (var deleted = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/RoomManagement/DeleteSelectedPricings",
                   new() { ["selectedPricingIds"] = yaz + "," + foreignPricing }))
            Assert.Equal(HttpStatusCode.Redirect, deleted.StatusCode);
        await ReadAsync();
        Assert.DoesNotContain(pricingsA, p => p.SeasonName == "Yaz");
        Assert.Equal(3, pricingsA.Count);
        AssertForeignUntouched();
    }
}
