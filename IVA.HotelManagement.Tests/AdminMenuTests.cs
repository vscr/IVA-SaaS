using IVA.HotelManagement.Web.Infrastructure;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class AdminMenuTests
{
    // Menü yeniden gruplaması (Codex panel menü incelemesi §4, 06.11.2026): Bugün bağımsız bağlantı + gruplar.
    // 22.11.2026 fiyat sadeleştirme: "Odalar ve Fiyatlar" ikiye ayrıldı — Odalar ve Fiyatlar.
    // 23.11.2026: Fiyatlar grubunda tek bağlantı, tek sayfa (/Admin/Prices); Sezon ve takvim ile Fiyat seçenekleri oraya taşındı.
    private static readonly string[] GroupLabels =
        { "Rezervasyon ve Ön Büro", "Odalar", "Fiyatlar", "Satış Kanalları", "Finans", "Web Sitesi", "Tesis ve Yönetim" };

    [Fact]
    public void TenantOwnerSeesScopedToolsButNotGlobalPages()
    {
        var groups = AdminMenu.Build(_ => true, isAdmin: true, isTenantOwner: true,
            tenantHosting: true, icalEnabled: true, agencyEnabled: true,
            extraServicesEnabled: true, channexEnabled: true);

        var keys = groups.SelectMany(group => group.Items).Select(item => item.Key).ToHashSet();
        Assert.Contains("Personnel", keys);
        Assert.Contains("SiteLanguages", keys);
        Assert.Contains("Prices", keys);
        Assert.DoesNotContain("RatePlan", keys);
        Assert.DoesNotContain("Pricing", keys);
        Assert.DoesNotContain("Languages", keys);
        Assert.DoesNotContain("AppLogs", keys);
        Assert.DoesNotContain("Permissions", keys);
        Assert.DoesNotContain("ChannelImport", keys);
        Assert.Equal(GroupLabels, groups.Select(g => g.Label));
        var links = groups.SelectMany(g => g.Items).ToArray();
        Assert.Equal(links.Length, links.Select(l => l.Key).Distinct().Count());
        Assert.Equal(links.Length, links.Select(l => l.Url).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(links.Length, links.Select(l => l.Label).Distinct().Count());
    }

    [Fact]
    public void FullOwnerMenuFollowsTheSevenGroupLayout()
    {
        var groups = AdminMenu.Build(_ => true, true, true, true, true, true, true, true);
        string[] Labels(string id) => groups.Single(g => g.Id == id).Items.Select(i => i.Label).ToArray();

        Assert.Equal(new[] { "FrontDesk", "Rooms", "Prices", "Channels", "Finance", "Website", "Management" }, groups.Select(g => g.Id));
        Assert.Equal(new[] { "Doluluk Takvimi", "Rezervasyonlar", "Misafirler", "Acenteler", "Günlük KBS", "Misafir Mesajları" }, Labels("FrontDesk"));
        Assert.Equal(new[] { "Odalar", "Oda tipleri", "Ek Hizmetler", "Oda Olanakları Kataloğu" }, Labels("Rooms"));
        Assert.Equal(new[] { "Fiyatlar" }, Labels("Prices"));
        // Acente A-a: tek "Acenteler" öğesi Rezervasyon ve Ön Büro grubunda; "Bekleyen Acente Onayları" kalktı.
        Assert.Equal(new[] { "Kanal Kaynağı", "Takvim Bağlantıları", "Kanal Yönetimi" }, Labels("Channels"));
        // 16.11.2026: Döviz Kurları ekranı kaldırıldı (anahtar platformda, kurlar otomatik; gösterim seçimi Ödeme Yöntemleri'nde).
        Assert.Equal(new[] { "Kasa", "Giderler", "Raporlar", "Ödeme Yöntemleri" }, Labels("Finance"));
        Assert.Equal(new[] { "Yayın Durumu", "Sayfalar ve Yasal Metinler", "Ana Sayfa ve Marka", "Tema", "İletişim ve Sosyal Bağlantılar",
            "Diller ve Çeviriler", "Arama ve Google" }, Labels("Website"));
        // 16.11.2026: Tesis Kimliği kaldırıldı; otel adı/işletme adı/türü Ana Sayfa ve Marka'da.
        Assert.Equal(new[] { "Konaklama ve Rezervasyon Kuralları", "İptal ve Ön Ödeme", "Şirket ve Vergi",
            "E-posta ve Bildirimler", "Entegrasyonlar ve Paketim", "Google Sheets", "Tanım Listeleri", "Personel ve Yetkiler" }, Labels("Management"));

        // 07.11.2026: Site Ayarları bölümlerinin her birinin kendi İngilizce adresi var; menüde ?tab= ve SiteSettings kalmadı.
        var urls = groups.SelectMany(g => g.Items).ToDictionary(i => i.Key, i => i.Url);
        Assert.Equal("/Admin/PaymentMethods", urls["PaymentMethods"]);
        Assert.Equal("/Admin/Theme", urls["Theme"]);
        Assert.Equal("/Admin/SiteLanguages", urls["SiteLanguages"]);
        Assert.Equal("/Admin/Prices", urls["Prices"]);
        Assert.Equal("/Admin/Calendar/IcalSettings", urls["IcalSettings"]);
        Assert.All(urls.Values, u => Assert.DoesNotContain("SiteSettings", u));
        Assert.All(urls.Values, u => Assert.DoesNotContain("?tab=", u));
        Assert.Equal(new[] { "/Admin/Branding", "/Admin/StayRules", "/Admin/CompanyTax", "/Admin/Contact",
                "/Admin/PaymentMethods", "/Admin/Integrations", "/Admin/EmailNotifications", "/Admin/Theme", "/Admin/SiteLanguages" },
            AdminMenu.SettingsSections.Select(s => s.Url));
    }

    [Fact]
    public void SettingsSectionRouteMatchesEveryPathAndNothingElse()
    {
        // Rota kalıbı sabit bir dizedir (öznitelik argümanı); bölüm listesiyle birebir aynı yolları taşımalı.
        var alternatives = System.Text.RegularExpressions.Regex.Match(AdminMenu.SettingsRoute, @"\^\((.*)\)\$").Groups[1].Value.Split('|');
        Assert.Equal(AdminMenu.SettingsSections.Select(s => s.Path).OrderBy(p => p), alternatives.OrderBy(p => p));
        // Var olan panel denetleyicileriyle çakışma yok.
        var controllers = typeof(AdminMenu).Assembly.GetTypes()
            .Where(t => t.Namespace == "IVA.HotelManagement.Web.Controllers.Admin" && t.Name.EndsWith("Controller", StringComparison.Ordinal))
            .Select(t => t.Name[..^"Controller".Length]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(alternatives, path => Assert.DoesNotContain(path, controllers));
        // İç anahtar, eski sekme adı ve adres parçası aynı bölümü bulur.
        Assert.Equal("/Admin/PaymentMethods", AdminMenu.SettingsUrl("odeme"));
        Assert.Equal("/Admin/PaymentMethods", AdminMenu.SettingsUrl("paymentmethods"));
        Assert.Equal("/Admin/Integrations", AdminMenu.SettingsUrl("moduller"));
        Assert.Null(AdminMenu.FindSettingsSection("bilinmeyen"));
    }

    [Theory]
    [InlineData(null, "marka", "SiteBrand")]
    [InlineData("", "marka", "SiteBrand")]
    [InlineData("genel", "marka", "SiteBrand")]
    [InlineData("GENEL", "marka", "SiteBrand")]
    [InlineData("moduller", "entegrasyonlar", "Integrations")]
    [InlineData("yasal", "sirket", "CompanyTax")]
    [InlineData("odeme", "odeme", "PaymentMethods")]
    [InlineData("iletisim", "iletisim", "SiteContact")]
    [InlineData("eposta", "eposta", "EmailNotifications")]
    [InlineData("tema", "tema", "Theme")]
    [InlineData("kimlik", "marka", "SiteBrand")]
    [InlineData("PropertyIdentity", "marka", "SiteBrand")]
    [InlineData("bilinmeyen", "marka", "SiteBrand")]
    public void OldAndUnknownSettingsTabsOpenANewSection(string? tab, string expectedTab, string expectedMenuKey)
    {
        var section = AdminMenu.ResolveSettingsSection(tab);
        Assert.Equal(expectedTab, section.Tab);
        Assert.Equal(expectedMenuKey, section.MenuKey);
    }

    [Fact]
    public void EverySettingsSectionHasAMenuItemWhoseLabelIsThePageTitle()
    {
        var items = AdminMenu.Build(_ => true, true, true, true, true, true, true, true).SelectMany(g => g.Items).ToDictionary(i => i.Key);
        foreach (var section in AdminMenu.SettingsSections)
        {
            var item = items[section.MenuKey];
            Assert.Equal(section.Label, item.Label);
            Assert.Equal(AdminMenu.SettingsUrl(section.Tab), item.Url);
        }
    }

    [Fact]
    public void DisabledModulesAndMissingPermissionsHideLinksAndEmptyGroups()
    {
        var granted = new HashSet<string> { "calendar.view", "rooms.view", "settings.view" };
        var groups = AdminMenu.Build(granted.Contains, isAdmin: false, isTenantOwner: false,
            tenantHosting: true, icalEnabled: false, agencyEnabled: false,
            extraServicesEnabled: false, channexEnabled: false);

        // 23.11.2026: Fiyatlar rooms.view ile de görünür (gecelik fiyat bölümü).
        Assert.Equal(new[] { "FrontDesk", "Rooms", "Prices", "Finance", "Website", "Management" }, groups.Select(group => group.Id));
        Assert.Equal(new[] { "Calendar", "Rooms", "RoomTypes", "Prices", "PaymentMethods", "SitePublish", "SiteBrand", "Theme", "SiteContact",
                "SiteLanguages", "Seo", "StayRules", "CancellationPolicy", "CompanyTax", "EmailNotifications",
                "Integrations", "Lookups" },
            groups.SelectMany(group => group.Items).Select(item => item.Key));
    }

    [Theory]
    [InlineData("translations.view", "/Admin/Translation")]
    [InlineData("roomtranslations.view", "/Admin/RoomTranslation")]
    [InlineData("settings.view", "/Admin/SiteLanguages")]
    public void LanguagesItemOpensTheFirstScreenTheUserMayOpen(string permission, string url)
    {
        var item = AdminMenu.Build(p => p == permission, false, false, true, false, false, false, false)
            .SelectMany(g => g.Items).Single(i => i.Key == "SiteLanguages");
        Assert.Equal(url, item.Url);
    }

    [Fact]
    public void SingleTenantAdminCanSeeGlobalPagesButNoDisabledChannelModule()
    {
        var groups = AdminMenu.Build(_ => true, isAdmin: true, isTenantOwner: false,
            tenantHosting: false, icalEnabled: false, agencyEnabled: false,
            extraServicesEnabled: false, channexEnabled: false);

        var keys = groups.SelectMany(group => group.Items).Select(item => item.Key).ToHashSet();
        Assert.Contains("Languages", keys);
        Assert.Contains("AppLogs", keys);
        Assert.Contains("Permissions", keys);
        Assert.DoesNotContain("SitePublish", keys);
        Assert.DoesNotContain("ChannelImport", keys);
        Assert.DoesNotContain("Channex", keys);
        Assert.DoesNotContain("Agencies", keys);
        Assert.DoesNotContain("Personnel", keys);
        Assert.DoesNotContain("Channels", groups.Select(g => g.Id));
    }

    [Fact]
    public void EveryModuleCombinationKeepsItsOwnVisibilityBoundary()
    {
        for (var mask = 0; mask < 16; mask++)
        {
            var ical = (mask & 1) != 0; var agency = (mask & 2) != 0;
            var extras = (mask & 4) != 0; var channex = (mask & 8) != 0;
            var groups = AdminMenu.Build(_ => true, true, true, true, ical, agency, extras, channex);
            var keys = groups.SelectMany(g => g.Items).Select(i => i.Key).ToHashSet();
            Assert.Equal(ical, keys.Contains("IcalSettings"));
            Assert.DoesNotContain("Approvals", keys); Assert.Equal(agency, keys.Contains("Agencies"));
            Assert.Equal(extras, keys.Contains("ExtraServices")); Assert.Equal(channex, keys.Contains("Channex"));
            Assert.Equal(ical || channex, keys.Contains("ChannelSource"));
            Assert.DoesNotContain("Languages", keys); Assert.DoesNotContain("Permissions", keys); Assert.DoesNotContain("AppLogs", keys);
            Assert.All(groups, g => Assert.NotEmpty(g.Items));
        }
    }

    [Fact]
    public void StaffKeepsOnlyFrontDeskLinksWithAllModulesEnabled()
    {
        var group = Assert.Single(AdminMenu.Build(StaffAccess.Permissions.Contains, false, false, true, true, true, true, true, isStaff: true));
        Assert.Equal("FrontDesk", group.Id);
        Assert.Equal(new[] { "Calendar", "Reservations" }, group.Items.Select(i => i.Key));
        Assert.Empty(AdminMenu.Build(_ => false, false, false, true, true, true, true, true));
    }

    [Theory]
    [InlineData("calendar.view", false)]
    [InlineData("calendar.ical", true)]
    public void CalendarViewingDoesNotGrantIcalManagement(string permission, bool visible)
    {
        var keys = AdminMenu.Build(p => p == permission, false, false, true, true, false, false, false)
            .SelectMany(g => g.Items).Select(i => i.Key).ToHashSet();
        Assert.Equal(visible, keys.Contains("IcalSettings"));
        Assert.DoesNotContain("Channex", keys); Assert.DoesNotContain("Agencies", keys); Assert.DoesNotContain("Personnel", keys);
    }

    [Fact]
    public void ExpenseCategoryOnlyManagerKeepsLookupsWithoutGainingSettingsOrFinance()
    {
        var group = Assert.Single(AdminMenu.Build(p => p == "expensecategories.view", false, false, true, false, false, false, false));
        Assert.Equal("Management", group.Id); Assert.Equal("Lookups", Assert.Single(group.Items).Key);
    }
}
