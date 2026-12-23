using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// docs/GUEST_CONTACT_ABOUT.md: İletişim sayfası (kartlar, yan sütun, en altta harita; yalnız adres girilmişse anahtarsız adres
/// haritası, kayıtlı embed adresi korunur) ve Hakkımızda sayfası (otomatik bölümler yalnız bu sayfada, verisi olmayan bölüm
/// basılmaz). Razor metni sayfaya sızmaz. Kaynak denetimleri her koşuda; HTTP turu yerel PostgreSQL ile (IVA_RUN_SQL_TESTS=1).
/// </summary>
public sealed class GuestContactAboutHttpTests
{
    private const string Embed = "https://www.google.com/maps/embed?pb=!1m18!2d29.1164!3d36.6217";
    private static readonly string[] Leaks = ["GuestContactInfo", "LocationMapModel", "GuestMap", "MapEmbed", "AboutPageModel", "LodgingLabels", "LocalizedText"];

    // ---------------------------------------------------------------- kaynak denetimleri

    [Fact]
    public void SharedMapPartialIsUsedByContactAndAboutAndTheCssUsesThemeVariables()
    {
        Assert.Contains("<partial name=\"_LocationMap\"", Web("Views", "Home", "Iletisim.cshtml"));
        Assert.Contains("<partial name=\"_LocationMap\"", Web("Views", "Page", "_AboutPage.cshtml"));
        var partial = Web("Views", "Shared", "_LocationMap.cshtml");
        Assert.Contains("loading=\"lazy\"", partial);
        Assert.Contains("title=", partial);

        var css = Web("wwwroot", "css", "pages", "guest-info.css");
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{3,6}\b", css);   // renkler yalnız --iva-* değişkenlerinden
        Assert.DoesNotMatch(new Regex(@"(?<![-\w])(margin|padding|border)-(left|right)\b|(?<![-\w])(left|right)\s*:|text-align:\s*(left|right)"), css);
        // "@(await X).Method(...)" tuzağı yeni görünümlerde yok.
        foreach (var view in new[] { Web("Views", "Home", "Iletisim.cshtml"), Web("Views", "Page", "_AboutPage.cshtml"), partial })
            Assert.DoesNotMatch(@"@\(await [^)]*\)\.", view);
    }

    // ---------------------------------------------------------------- İletişim

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ContactMapFallsBackToTheAddressAtTheBottomAndHidesWithoutData()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "contact-map", BusinessTypes.Bungalow);
        using var guest = host.Client(hotel.Host);

        // Adres yok, harita kodu yok: konum bölümü ve iframe yok; rezervasyon kutusu her zaman var.
        var empty = Main(await PageAsync(guest, "/iletisim"));
        Assert.DoesNotContain("id=\"location\"", empty);
        Assert.DoesNotContain("<iframe", empty);
        Assert.DoesNotContain("data-contact-card=", empty);
        Assert.DoesNotContain("data-contact-stay-info", empty);
        Assert.DoesNotContain("data-contact-social", empty);
        Assert.Contains("data-contact-book", empty);
        Assert.Contains("href=\"/Reservation/Create\"", empty);
        Assert.Contains("href=\"/Reservation/Track\"", empty);
        Assert.Contains("Rezervasyonumu sorgula", empty);

        // Yalnız adres: anahtarsız adres haritası, sayfanın son bölümü (formdan ve yan sütundan sonra).
        await SetAsync(host, hotel, "contact_address", "Örnek Mah. 1, Fethiye");
        var page = await PageAsync(guest, "/iletisim");
        var main = Main(page);
        var iframe = Regex.Match(main, "<iframe[^>]*>").Value;
        Assert.Contains("src=\"https://maps.google.com/maps?q=%C3%96rnek%20Mah.%201%2C%20Fethiye&hl=tr&output=embed\"", iframe);
        Assert.Contains("data-map-source=\"address\"", iframe);
        Assert.Contains("loading=\"lazy\"", iframe);
        Assert.Contains("title=\"Konum haritası: Örnek Mah. 1, Fethiye\"", iframe);
        Assert.DoesNotContain("key=", iframe);
        var location = main.IndexOf("<section class=\"location-map-section\" id=\"location\"", StringComparison.Ordinal);
        Assert.True(location > main.IndexOf("id=\"contactForm\"", StringComparison.Ordinal));
        Assert.True(location > main.IndexOf("class=\"contact-aside\"", StringComparison.Ordinal));
        Assert.DoesNotContain("<section", main[(location + 10)..]);
        Assert.Contains("<h2 class=\"location-map-title\" id=\"locationTitle\">Konum</h2>", main);
        Assert.Contains("href=\"https://www.google.com/maps/search/?api=1&query=%C3%96rnek%20Mah.%201%2C%20Fethiye\"", main);
        // Adres kartı haritaya götürür.
        Assert.Matches("<a href=\"#location\" class=\"contact-card contact-card-link\" data-contact-card=\"address\">", main);
        Assert.Contains("~/css/pages/guest-info.css".Replace("~", ""), page);
        AssertNoLeaks(page);

        var en = Main(await PageAsync(guest, "/en/iletisim"));
        Assert.Contains("&hl=en&output=embed", en);
        Assert.Contains(">Location</h2>", en);
        Assert.Contains("Plan your stay", en);

        // Otel haritayı kapattı: adres kartı kalır, harita ve bağlantı yok.
        await SetAsync(host, hotel, MapEmbed.DisabledKey, "true");
        var off = Main(await PageAsync(guest, "/iletisim"));
        Assert.DoesNotContain("<iframe", off);
        Assert.DoesNotContain("id=\"location\"", off);
        Assert.Matches("<div class=\"contact-card\" data-contact-card=\"address\">", off);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ContactKeepsTheStoredEmbedAndShowsCardsAndInfoOnlyWhenEntered()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "contact-rich", null);
        await SetAsync(host, hotel, "contact_address", "Fethiye");
        await SetAsync(host, hotel, "contact_map_url", Embed);
        await SetAsync(host, hotel, "contact_phone", "+90 532 111 22 33");
        await SetAsync(host, hotel, "whatsapp_number", "905321112233");
        await SetAsync(host, hotel, "contact_email", "otel@example.test");
        await SetAsync(host, hotel, "facebook_url", "https://facebook.com/otel");
        await SetAsync(host, hotel, "instagram_url", "javascript:alert(1)");
        await SetAsync(host, hotel, StayPolicy.CheckInTimeKey, "14:00");
        await SetAsync(host, hotel, StayPolicy.CheckOutTimeKey, "11:00");
        await SetAsync(host, hotel, GuestContactInfo.HoursKey("tr"), "Her gün 08:00–22:00");
        await SetAsync(host, hotel, GuestContactInfo.DirectionsKey("tr"), "Havalimanından 20 dk.\nOtopark ücretsiz.");
        using var guest = host.Client(hotel.Host);

        var page = await PageAsync(guest, "/iletisim");
        var main = Main(page);
        var iframe = Regex.Match(main, "<iframe[^>]*>").Value;
        Assert.Contains($"src=\"{Embed}\"", iframe);
        Assert.Contains("data-map-source=\"embed\"", iframe);
        Assert.Single(Regex.Matches(main, "<iframe"));

        Assert.Equal(new[] { "address", "phone", "whatsapp", "email" },
            Regex.Matches(main, "data-contact-card=\"(\\w+)\"").Select(m => m.Groups[1].Value));
        Assert.Contains("href=\"https://wa.me/905321112233\"", main);
        Assert.Contains("<p dir=\"ltr\">+905321112233</p>", main);
        Assert.Contains("href=\"tel:+905321112233\"", main);

        // Sosyal: yalnız http/https bağlantı.
        var social = Regex.Match(main, "<div class=\"contact-social\"[\\s\\S]*?</div>").Value;
        Assert.Contains("data-social=\"facebook\"", social);
        Assert.DoesNotContain("javascript:", main);

        var stay = Regex.Match(main, "<div class=\"contact-info-box\" data-contact-stay-info>[\\s\\S]*?</dl>").Value;
        Assert.Matches("Giriş Saati</dt>\\s*<dd dir=\"ltr\">14:00</dd>", stay);
        Assert.Matches("Çıkış Saati</dt>\\s*<dd dir=\"ltr\">11:00</dd>", stay);
        Assert.Matches("İletişim saatleri</dt>\\s*<dd>Her gün 08:00–22:00</dd>", stay);
        Assert.Matches("<p>Havalimanından 20 dk\\.</p>\\s*<p>Otopark ücretsiz\\.</p>", stay);
        AssertNoLeaks(page);

        // İngilizce metin yok: Türkçe metin dil işaretiyle.
        var en = Main(await PageAsync(guest, "/en/iletisim"));
        Assert.Matches("Contact hours</dt>\\s*<dd lang=\"tr\" dir=\"ltr\">Her gün 08:00–22:00</dd>", en);

        // Arapça sayfa: RTL, aynı bloklar.
        var ar = await PageAsync(guest, "/ar/iletisim");
        Assert.Matches("<html[^>]*dir=\"rtl\"", ar);
        Assert.Contains("data-contact-card=\"whatsapp\"", ar);
        Assert.Contains($"src=\"{Embed}\"", Main(ar));   // kayıtlı embed adresi dile göre değiştirilmez
    }

    // ---------------------------------------------------------------- Hakkımızda

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AboutPageGetsAutomaticSectionsAndOtherPagesStayAsTheyWere()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "about-rich", BusinessTypes.Bungalow);
        await SetAsync(host, hotel, "contact_address", "Fethiye");
        await SetAsync(host, hotel, StayPolicy.CheckInTimeKey, "14:00");
        await SetAsync(host, hotel, StayPolicy.CheckOutTimeKey, "11:00");
        await SetAsync(host, hotel, StayPolicy.PetsKey, StayPolicy.Allowed);
        await SetAsync(host, hotel, "site_tagline", "Denize sıfır bungalovlar");

        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var wifi = new Feature { IconClass = "bi bi-about-wifi", Kind = FeatureKind.Amenity, Translations = [new() { LanguageCode = "tr", Name = "Wi-Fi" }, new() { LanguageCode = "en", Name = "Wi-Fi EN" }] };
            var jacuzzi = new Feature { IconClass = "bi bi-about-jacuzzi", Kind = FeatureKind.Amenity, Translations = [new() { LanguageCode = "tr", Name = "Jakuzi" }] };
            db.Features.AddRange(wifi, jacuzzi);
            var a = new Room { RoomCode = "A1", Name = "Bungalov A", IsActive = true, Capacity = 2, BasePrice = 1000 };
            var b = new Room { RoomCode = "B1", Name = "Bungalov B", IsActive = true, Capacity = 2, BasePrice = 1000 };
            db.Rooms.AddRange(a, b);
            await db.SaveChangesAsync();
            db.RoomFeatures.AddRange(
                new RoomFeature { RoomId = a.Id, FeatureId = jacuzzi.Id, SortOrder = 0 },
                new RoomFeature { RoomId = a.Id, FeatureId = wifi.Id, SortOrder = 1 },
                new RoomFeature { RoomId = b.Id, FeatureId = wifi.Id, SortOrder = 0 });
            db.Pages.AddRange(
                new Page { Slug = "hakkimizda", Title = "Hakkımızda", Content = "Ailece işlettiğimiz küçük bir tesis.", IsPublished = true, ShowInMenu = true, CoverImagePath = "/uploads/pages/about-cover.jpg" },
                new Page { Slug = "ulasim", Title = "Ulaşım", Content = "Otobüsle gelinir.", IsPublished = true },
                new Page
                {
                    Slug = "galeri", Title = "Galeri", PageType = PageType.Gallery, IsPublished = true,
                    Images = Enumerable.Range(1, 5).Select(i => new PageImage { FilePath = $"/uploads/pages/g{i}.jpg", DisplayOrder = i }).ToList()
                });
            await db.SaveChangesAsync();
        }

        using var guest = host.Client(hotel.Host);
        var page = await PageAsync(guest, "/hakkimizda");
        var main = Main(page);

        // Düz başlık (P2 gibi): fotoğraflı başlık bandı yok; kapak metnin yanında.
        Assert.DoesNotContain("page-header", main);
        Assert.DoesNotContain("data-parallax", main);
        Assert.Contains("<h1 class=\"info-title\">Hakkımızda</h1>", main);
        Assert.Contains("<p class=\"info-subline\">Denize sıfır bungalovlar</p>", main);
        Assert.Contains("Ailece işlettiğimiz küçük bir tesis.", main);
        Assert.Contains("about-intro-grid has-media", main);
        Assert.Contains("path=" + Uri.EscapeDataString("/uploads/pages/about-cover.jpg"), Regex.Match(main, "<figure class=\"about-intro-media\">[\\s\\S]*?</figure>").Value);

        // Sıra: bir bakışta → olanaklar → galeri → konum → çağrı.
        var order = new[] { "data-about-section=\"facts\"", "data-about-section=\"amenities\"", "data-about-section=\"gallery\"", "id=\"location\"", "data-about-section=\"cta\"" }
            .Select(marker => main.IndexOf(marker, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, order);
        Assert.Equal(order.OrderBy(i => i), order);

        Assert.Matches("data-about-fact=\"units\">[\\s\\S]*?<strong class=\"about-fact-value\">2 bungalov</strong>", main);
        Assert.Matches("data-about-fact=\"checkin\">[\\s\\S]*?>14:00</strong>", main);
        Assert.Matches("data-about-fact=\"checkout\">[\\s\\S]*?>11:00</strong>", main);
        Assert.Matches("data-about-fact=\"pets\">[\\s\\S]*?>Kabul ediliyor</strong>", main);
        // İki odada olan olanak önce.
        Assert.Equal(new[] { "Wi-Fi", "Jakuzi" },
            Regex.Matches(main, "<li class=\"about-amenity\"><i class=\"[^\"]+\" aria-hidden=\"true\"></i><span>([^<]+)</span>").Select(m => m.Groups[1].Value));
        // Galerinin ilk satırı (4) ve tamamına bağlantı (5).
        var gallery = Regex.Match(main, "<section class=\"gallery-section about-gallery-section\"[\\s\\S]*?</section>").Value;
        Assert.Equal(4, Regex.Matches(gallery, "<figure class=\"cms-gallery-item").Count);
        Assert.Contains("href=\"/galeri\"", gallery);
        Assert.Contains("(5)", gallery);
        Assert.Contains("cms-gallery.js", page);
        Assert.Contains("data-map-source=\"address\"", main);
        var cta = Regex.Match(main, "data-about-section=\"cta\"[\\s\\S]*?</section>").Value;
        Assert.Contains("href=\"/Reservation/Create\"", cta);
        Assert.Contains("href=\"/iletisim\"", cta);
        AssertNoLeaks(page);

        // İngilizce: birim çoğulu ve dilin olanak adı.
        var en = Main(await PageAsync(guest, "/en/hakkimizda"));
        Assert.Contains(">2 bungalows</strong>", en);
        Assert.Contains("<span>Wi-Fi EN</span>", en);
        Assert.Contains("At a glance", en);

        // Başka içerik sayfası etkilenmez: başlık bandı aynı, otomatik bölüm ve harita yok.
        var other = Main(await PageAsync(guest, "/ulasim"));
        Assert.Contains("class=\"page-header", other);
        Assert.DoesNotContain("data-about-section", other);
        Assert.DoesNotContain("id=\"location\"", other);
        Assert.DoesNotContain("info-title-block", other);
        // Galeri sayfası da aynı kalır.
        var galleryPage = Main(await PageAsync(guest, "/galeri"));
        Assert.DoesNotContain("data-about-section", galleryPage);
        Assert.Equal(5, Regex.Matches(galleryPage, "<figure class=\"cms-gallery-item").Count);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AboutPageWithoutDataShowsOnlyTheTextAndTheCallToAction()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "about-empty", null);
        await using (var scope = await ScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Pages.Add(new Page { Slug = "hakkimizda", Title = "Hakkımızda", Content = "Kısa metin.", IsPublished = true });
            await db.SaveChangesAsync();
        }
        using var guest = host.Client(hotel.Host);

        var page = await PageAsync(guest, "/hakkimizda");
        var main = Main(page);
        Assert.Contains("Kısa metin.", main);
        Assert.DoesNotContain("has-media", main);
        Assert.DoesNotContain("about-intro-media", main);
        Assert.Equal(new[] { "cta" }, Regex.Matches(main, "data-about-section=\"(\\w+)\"").Select(m => m.Groups[1].Value));
        Assert.DoesNotContain("<iframe", main);
        Assert.DoesNotContain("info-subline", main);
        AssertNoLeaks(page);
    }

    // ---------------------------------------------------------------- yardımcılar

    private sealed record Hotel(Guid Id, string Host);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug, string? businessType)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        var settings = sp.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync(SitePublication.SetupCompletedKey, "true");
        await settings.SetValueAsync("site_languages", "tr,en,ar");
        if (businessType != null) await settings.SetValueAsync(BusinessTypes.SettingKey, businessType);
        return new Hotel(result.Tenant.Id, domain.Host);
    }

    private static async Task SetAsync(IsolatedSaasHost host, Hotel hotel, string key, string? value)
    {
        await using var scope = await ScopeAsync(host, hotel.Id);
        await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(key, value);
    }

    private static async Task<AsyncServiceScope> ScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }

    private static async Task<string> PageAsync(HttpClient client, string path) =>
        WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, path));

    private static string Main(string page)
    {
        var main = Regex.Match(page, "<main[\\s\\S]*</main>").Value;
        Assert.NotEmpty(main);
        return main;
    }

    private static void AssertNoLeaks(string page)
    {
        foreach (var leak in Leaks)
            Assert.DoesNotContain(leak, page);
        Assert.DoesNotContain(".Label(", page);
        Assert.DoesNotContain("[contact.", page);
        Assert.DoesNotContain("[about.", page);
        Assert.DoesNotContain("[location.", page);
    }

    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine([IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", .. parts]));
}
