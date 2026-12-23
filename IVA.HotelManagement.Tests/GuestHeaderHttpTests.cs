using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Misafir sitesi üst menüsü ve efektler (docs/GUEST_HEADER_EFFECTS.md §5). Saf kurallar (Keşfet bölme, etkin sayfa,
/// dil adresi) ve kaynak denetimleri her koşuda; HTTP turu (menü 0 / 3 / 6 CMS sayfasıyla, aria-current, dil seçici,
/// Panel bağlantısı, RTL) yerel PostgreSQL ile (IVA_RUN_SQL_TESTS=1).
/// </summary>
public sealed class GuestHeaderHttpTests
{
    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine([IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", .. parts]));

    // ---------------------------------------------------------------- saf kurallar

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(4, 2, 2)]
    [InlineData(6, 2, 4)]
    public void ExploreMenuOnlyWhenMoreThanThreePagesAndFirstTwoStayTopLevel(int count, int topLevel, int explore)
    {
        var pages = Enumerable.Range(1, count).Select(i => "p" + i).ToList();
        var (top, rest) = SiteMenu.Split(pages);
        Assert.Equal(topLevel, top.Count);
        Assert.Equal(explore, rest.Count);
        Assert.Equal(pages, top.Concat(rest));
    }

    [Theory]
    [InlineData("/", "/", false, "page")]
    [InlineData("/Room", "/Room", true, "page")]
    [InlineData("/room/", "/Room", true, "page")]
    [InlineData("/Room/Details/5", "/Room", true, "true")]
    [InlineData("/Room/Details/5", "/Room", false, null)]
    [InlineData("/Roomx", "/Room", true, null)]
    [InlineData("/Room", "/", true, null)]
    [InlineData("/ar/Room/Details/5", "/ar/Room", true, "true")]
    [InlineData("/ar", "/ar", false, "page")]
    [InlineData("/hakkimizda?x=1", "/hakkimizda", false, "page")]
    public void CurrentPageMarking(string current, string link, bool section, string? expected) =>
        Assert.Equal(expected, SiteMenu.Current(current, link, section));

    [Theory]
    [InlineData("/Room/Details/1", "tr", "en", "/en/Room/Details/1")]
    [InlineData("/", "tr", "ar", "/ar")]
    [InlineData("/en/Room", "en", "tr", "/Room")]
    [InlineData("/en", "en", "tr", "/")]
    public void LanguageSwitchKeepsThePage(string path, string from, string to, string expected) =>
        Assert.Equal(expected, SiteMenu.SwitchLanguageUrl(path, from, to));

    // ---------------------------------------------------------------- kaynak denetimleri

    [Fact]
    public void HeaderAndEffectsAreOwnCodeWithLogicalPropertiesAndOnlyInTheGuestLayout()
    {
        var physical = new Regex(@"(?<![-\w])(margin|padding|border)-(left|right)\b|(?<![-\w])(left|right)\s*:|text-align:\s*(left|right)|(?<![-\w])(width|height)\s*:",
            RegexOptions.IgnoreCase);
        foreach (var css in new[] { "site-header.css", "site-effects.css" })
        {
            var src = Web("wwwroot", "css", css);
            Assert.DoesNotMatch(physical, src);
            // Renkler yalnız tema değişkenlerinden (fotoğraf üstü beyaz ve gölgeler hariç sabit hex yok).
            Assert.DoesNotMatch(@"#[0-9A-Fa-f]{6}\b", src);
        }

        var layout = Web("Views", "Shared", "_Layout.cshtml");
        Assert.Contains("<partial name=\"_SiteHeader\" model=\"siteHeader\" />", layout);
        Assert.Contains("~/css/site-header.css", layout);
        Assert.Contains("~/css/site-effects.css", layout);
        Assert.Contains("~/js/site-effects.js", layout);
        // Rezervasyon sihirbazı / ödeme kabuğunda dekoratif efekt yok.
        var booking = Web("Views", "Shared", "_BookingLayout.cshtml");
        Assert.DoesNotContain("site-effects", booking);
        Assert.DoesNotContain("data-reveal", booking);

        // Lisanssız tema ve yasaklı kütüphaneler yok; CDN'den yeni kütüphane eklenmedi.
        foreach (var src in new[] { layout, Web("Views", "Shared", "_SiteHeader.cshtml"), Web("wwwroot", "js", "site-effects.js"), Web("wwwroot", "js", "site.js") })
        {
            Assert.DoesNotContain("wow", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("lenis", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("swiper", src, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("preloader", src, StringComparison.OrdinalIgnoreCase);
        }

        // Hareketi azalt: belirme, yakınlaşma, giriş animasyonu kapalı.
        var effects = Web("wwwroot", "css", "site-effects.css");
        Assert.Contains("@media print, (prefers-reduced-motion: reduce)", effects);
        Assert.Contains("@media (prefers-reduced-motion: no-preference)", effects);
        Assert.Matches(@"html\.js-reveal \.reveal-pending \{\s*opacity: 0;", effects);
    }

    // ---------------------------------------------------------------- HTTP

    private sealed record Hotel(Guid Id, string Host, string Email);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug, email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        var settings = sp.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync(SitePublication.SetupCompletedKey, "true");
        await settings.SetValueAsync("site_languages", "tr,en,ar");
        return new Hotel(result.Tenant.Id, slug + ".localhost", email);
    }

    private static async Task AddMenuPagesAsync(IsolatedSaasHost host, Hotel hotel, int from, int to)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var pages = scope.ServiceProvider.GetRequiredService<IPageService>();
        for (var i = from; i <= to; i++)
        {
            var saved = await pages.CreateAsync(new PageEditDto
            {
                Title = "Menu Sayfasi " + i, Slug = "menu-" + i, MenuTitle = "Menü " + i, Content = "Metin " + i,
                IsPublished = true, ShowInMenu = true, SortOrder = i
            });
            Assert.True(saved.Success, saved.ErrorMessage);
        }
    }

    private static string Header(string html)
    {
        var start = html.IndexOf("<header class=\"site-header", StringComparison.Ordinal);
        var end = html.IndexOf("<main>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "üst menü bulunamadı");
        return html[start..end];
    }

    private static string DesktopNav(string header)
    {
        var start = header.IndexOf("<nav class=\"site-nav\"", StringComparison.Ordinal);
        return header[start..header.IndexOf("</nav>", start, StringComparison.Ordinal)];
    }

    private static List<string> TopLevelLabels(string nav) =>
        Regex.Matches(nav, "<a class=\"site-nav-link\" href=\"[^\"]*\"[^>]*>([^<]*)</a>")
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MenuSplitsIntoExploreOnlyAboveThreePagesAndMarksTheCurrentPage()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "header-menu");
        using var guest = host.Client(hotel.Host);

        // 0 sayfa: yalnız sabit bağlantılar, Keşfet yok; ana sayfada hero üstünde şeffaf, Ana Sayfa işaretli.
        var home = await IsolatedSaasHost.PageAsync(guest, "/");
        var header = Header(home);
        Assert.Contains("class=\"site-header is-transparent", header);
        Assert.Contains("data-variant=\"classic\"", header);
        Assert.DoesNotContain("siteExploreMenu", header);
        Assert.Equal(["Ana Sayfa", "Odalarımız", "İletişim"], TopLevelLabels(DesktopNav(header)));
        Assert.Contains("<a class=\"site-nav-link\" href=\"/\" aria-current=\"page\">", header);
        Assert.Contains("id=\"siteOverlay\" role=\"dialog\" aria-modal=\"true\"", home);
        Assert.Contains("data-site-overlay-open", header);
        Assert.Contains("id=\"backToTop\"", home);
        Assert.Contains("site-effects.js", home);
        Assert.Contains("data-parallax", home);

        // Hero'su olmayan sayfa baştan dolu; oda detayı Odalar bölümünü işaretler.
        var rooms = Header(await IsolatedSaasHost.PageAsync(guest, "/Room"));
        Assert.Contains("class=\"site-header is-solid", rooms);
        Assert.Contains("href=\"/Room\" aria-current=\"page\"", rooms);
        Assert.DoesNotContain("href=\"/\" aria-current", rooms);

        // 3 sayfa: hepsi üst düzeyde, Keşfet yok.
        await AddMenuPagesAsync(host, hotel, 1, 3);
        header = Header(await IsolatedSaasHost.PageAsync(guest, "/"));
        Assert.DoesNotContain("siteExploreMenu", header);
        Assert.Equal(["Ana Sayfa", "Odalarımız", "İletişim", "Menü 1", "Menü 2", "Menü 3"], TopLevelLabels(DesktopNav(header)));

        // 6 sayfa: ilk 2 üst düzeyde, kalan 4 Keşfet'te (panel sırası); telefon katmanında hepsi düz liste.
        await AddMenuPagesAsync(host, hotel, 4, 6);
        var six = await IsolatedSaasHost.PageAsync(guest, "/");
        header = Header(six);
        var nav = DesktopNav(header);
        Assert.Equal(["Ana Sayfa", "Odalarımız", "İletişim", "Menü 1", "Menü 2"], TopLevelLabels(nav));
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"siteExploreMenu\" data-site-dropdown-toggle>", nav);
        Assert.Contains("<span>Keşfet</span>", WebUtility.HtmlDecode(nav));
        var explore = Regex.Match(nav, "<ul class=\"site-dropdown-menu\" id=\"siteExploreMenu\" hidden>(.*?)</ul>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal(["/menu-3", "/menu-4", "/menu-5", "/menu-6"],
            Regex.Matches(explore, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList());
        var overlay = six[six.IndexOf("id=\"siteOverlay\"", StringComparison.Ordinal)..];
        foreach (var i in Enumerable.Range(1, 6)) Assert.Contains($"href=\"/menu-{i}\"", overlay);

        // Keşfet'teki sayfadayken alt bağlantı aria-current, açılır başlık işaretli.
        var inExplore = DesktopNav(Header(await IsolatedSaasHost.PageAsync(guest, "/menu-5")));
        Assert.Contains("site-dropdown-toggle is-current", inExplore);
        Assert.Contains("<a class=\"site-dropdown-link\" href=\"/menu-5\" aria-current=\"page\">", inExplore);
        Assert.DoesNotContain("href=\"/menu-4\" aria-current", inExplore);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task LanguageSelectorRtlAndPanelLink()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "header-lang");
        await AddMenuPagesAsync(host, hotel, 1, 4);
        using var guest = host.Client(hotel.Host);

        // Dil seçici: bayrak + kod, aynı sayfanın diğer dillerdeki adresi, etkin dil işaretli.
        var page = await IsolatedSaasHost.PageAsync(guest, "/Room");
        var header = Header(page);
        Assert.Contains("aria-controls=\"siteLangMenu\"", header);
        var langMenu = Regex.Match(header, "id=\"siteLangMenu\" hidden>(.*?)</ul>", RegexOptions.Singleline).Groups[1].Value;
        Assert.Equal(["/Room", "/en/Room", "/ar/Room"], Regex.Matches(langMenu, "href=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList());
        Assert.Matches("href=\"/Room\"\\s+lang=\"tr\" hreflang=\"tr\" aria-current=\"true\"", langMenu);
        // Ziyaretçiye Panel bağlantısı yok.
        Assert.DoesNotContain("data-site-panel-link", header);

        // RTL: dir="rtl", bağlantılar /ar önekli, etkin sayfa önekli adresle eşleşir.
        var arabic = await IsolatedSaasHost.PageAsync(guest, "/ar/Room");
        Assert.Contains("<html lang=\"ar\" dir=\"rtl\"", arabic);
        header = Header(arabic);
        Assert.Contains("href=\"/ar/Room\" aria-current=\"page\"", header);
        Assert.Contains("href=\"/ar/menu-3\"", header);
        Assert.Matches("href=\"/ar/Room\"\\s+lang=\"ar\" hreflang=\"ar\" aria-current=\"true\"", header);
        Assert.Contains("rtl.css", arabic);

        // Otel sahibi girişliyken Panel bağlantısı menüde ve telefon katmanında.
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var ownerPage = await IsolatedSaasHost.PageAsync(owner, "/");
        Assert.Contains("href=\"/Admin/Dashboard\" data-site-panel-link", Header(ownerPage));
        Assert.Contains("<a class=\"site-overlay-contact\" href=\"/Admin/Dashboard\">", ownerPage);
    }
}
