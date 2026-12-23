using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static string MenuNavigation(string html)
    {
        var match = Regex.Match(html, "<nav class=\"sidebar-nav\"[^>]*>(.*?)</nav>", RegexOptions.Singleline);
        Assert.True(match.Success, "Tenant sidebar was not rendered."); return match.Groups[1].Value;
    }
    private static string[] MenuAddresses(string navigation) => Regex.Matches(navigation,
        "<a href=\"([^\"]+)\" class=\"sidebar-(?:sub)?link", RegexOptions.Singleline)
        .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToArray();
    private static void MenuActive(string navigation, string address, string? group)
    {
        var current = Regex.Matches(navigation, "<a href=\"([^\"]+)\"[^>]*aria-current=\"page\"", RegexOptions.Singleline);
        Assert.Equal(address, Assert.Single(current).Groups[1].Value);
        var opened = Regex.Matches(navigation, "<button[^>]*aria-expanded=\"true\"[^>]*aria-controls=\"([^\"]+)\"", RegexOptions.Singleline);
        if (group == null) Assert.Empty(opened);
        else
        {
            var id = Assert.Single(opened).Groups[1].Value; Assert.Equal("menu" + group, id);
            Assert.Contains("id=\"" + id + "\"", navigation);
        }
    }
    private static async Task MenuModules(IsolatedSaasHost host, Hotel hotel, bool enabled)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic menu",
            enabled ? [ModuleKeys.IcalSync, ModuleKeys.Agency, ModuleKeys.ExtraServices] : []);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminMenuHttpGroupsActivePagesAndWarmTenantModuleChangesStayConsistent()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "menu-a"); var b = await HotelAsync(host, "menu-b");
        await MenuModules(host, a, true); await MenuModules(host, b, false);
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email); await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var before = await RefundHttpDigest(host);
        // Menü yeniden gruplaması (06.11.2026): Site Ayarları bölümleri ayrı menü öğeleridir. 07.11.2026'dan beri her bölümün
        // kendi İngilizce adresi var; eski /Admin/SiteSettings?tab= adresleri kalıcı olarak yeni bölüme yönlenir.
        foreach (var (legacy, target) in new[] {
            ("/Admin/SiteSettings", "/Admin/Branding"), ("/Admin/SiteSettings?tab=genel", "/Admin/Branding"),
            ("/Admin/SiteSettings?tab=marka", "/Admin/Branding"), ("/Admin/SiteSettings?tab=kimlik", "/Admin/Branding"),
            // 16.11.2026: Tesis Kimliği ve Döviz Kurları ekranları kaldırıldı; eski adresler alanların yeni yerine gider.
            ("/Admin/PropertyIdentity", "/Admin/Branding#businessIdentity"), ("/Admin/ExchangeRates", "/Admin/PaymentMethods#exchangeDisplay"),
            ("/Admin/ExchangeRate", "/Admin/PaymentMethods#exchangeDisplay"),
            ("/Admin/SiteSettings?tab=kurallar", "/Admin/StayRules"), ("/Admin/SiteSettings?tab=yasal", "/Admin/CompanyTax"),
            ("/Admin/SiteSettings?tab=sirket", "/Admin/CompanyTax"), ("/Admin/SiteSettings?tab=iletisim", "/Admin/Contact"),
            ("/Admin/SiteSettings?tab=odeme", "/Admin/PaymentMethods"), ("/Admin/SiteSettings?tab=moduller", "/Admin/Integrations"),
            ("/Admin/SiteSettings?tab=entegrasyonlar", "/Admin/Integrations"), ("/Admin/SiteSettings?tab=eposta", "/Admin/EmailNotifications"),
            ("/Admin/SiteSettings?tab=tema", "/Admin/Theme"), ("/Admin/SiteSettings?tab=diller", "/Admin/SiteLanguages"),
            ("/Admin/SiteSettings?tab=bilinmeyen", "/Admin/Branding"), ("/Admin/Lookup?tab=kaynaklar", "/Admin/Lookup?tab=sources"),
            ("/Admin/Lookup?tab=odeme", "/Admin/Lookup?tab=payment-types"), ("/Admin/Lookup?tab=gider", "/Admin/Lookup?tab=expense-categories") })
        {
            using var moved = await ca.GetAsync(legacy);
            Assert.Equal(HttpStatusCode.MovedPermanently, moved.StatusCode);
            Assert.Equal(target, moved.Headers.Location!.OriginalString);
        }
        foreach (var (address, active, group) in new (string, string, string?)[] {
            ("/Admin/Dashboard", "/Admin/Dashboard", null), ("/Admin/Calendar", "/Admin/Calendar", "FrontDesk"),
            ("/Admin/RoomManagement", "/Admin/RoomManagement", "Rooms"), ("/Admin/Report", "/Admin/Report", "Finance"),
            // 23.11.2026: Fiyatlar tek sayfa (/Admin/Prices); eski Sezon ve takvim ile Fiyat seçenekleri adresleri oraya yönlenir.
            ("/Admin/RoomType", "/Admin/RoomType", "Rooms"), ("/Admin/Prices", "/Admin/Prices", "Prices"),
            ("/Admin/PageManagement", "/Admin/PageManagement", "Website"), ("/Admin/Branding", "/Admin/Branding", "Website"),
            ("/Admin/Theme", "/Admin/Theme", "Website"), ("/Admin/Contact", "/Admin/Contact", "Website"),
            ("/Admin/SiteLanguages", "/Admin/SiteLanguages", "Website"),
            ("/Admin/StayRules", "/Admin/StayRules", "Management"), ("/Admin/CompanyTax", "/Admin/CompanyTax", "Management"),
            ("/Admin/Integrations", "/Admin/Integrations", "Management"), ("/Admin/EmailNotifications", "/Admin/EmailNotifications", "Management"),
            ("/Admin/PaymentMethods", "/Admin/PaymentMethods", "Finance"), ("/admin/paymentmethods", "/Admin/PaymentMethods", "Finance"),
            ("/Admin/Translation", "/Admin/SiteLanguages", "Website"),
            ("/Admin/RoomTranslation", "/Admin/SiteLanguages", "Website"),
            ("/Admin/Calendar/IcalSettings", "/Admin/Calendar/IcalSettings", "Channels") })
        {
            var nav = MenuNavigation(await IsolatedSaasHost.PageAsync(ca, address)); MenuActive(nav, active, group);
            var labels = Regex.Matches(nav, "<button[^>]*class=\"sidebar-group-toggle[^\"]*\"[^>]*>.*?<span>(.*?)</span>", RegexOptions.Singleline)
                .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value));
            Assert.Equal(new[] { "Rezervasyon ve Ön Büro", "Odalar", "Fiyatlar", "Satış Kanalları", "Finans", "Web Sitesi", "Tesis ve Yönetim" }, labels);
            var links = MenuAddresses(nav); Assert.Equal(links.Length, links.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains("/Admin/Personnel", links);
            foreach (var hidden in new[] { "/Admin/Language", "/Admin/Permission", "/Admin/AppLog", "/admin/ChannelManager" }) Assert.DoesNotContain(hidden, links);
        }
        var moduleLinks = new[] { "/Admin/Calendar/IcalSettings", "/Admin/Agency", "/Admin/ExtraService" }; // Acente A-a: onaylar /Admin/Agency içinde
        foreach (var enabled in new[] { false, true })
        {
            await MenuModules(host, a, enabled);
            var linksA = MenuAddresses(MenuNavigation(await IsolatedSaasHost.PageAsync(ca, "/Admin/Calendar")));
            var linksB = MenuAddresses(MenuNavigation(await IsolatedSaasHost.PageAsync(cb, "/Admin/Calendar")));
            foreach (var link in moduleLinks) { Assert.Contains(link, linksA); Assert.Contains(link, linksB); } // Standart pakette her zaman açık.
        }
        Assert.Equal(before, await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminMenuHttpRoleChangesReadOnlyLicenseAndHostBoundariesKeepServerEnforcement()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "menu-access"); var b = await HotelAsync(host, "menu-other"); await MenuModules(host, a, true);
        var cookies = new CookieContainer(); using var owner = host.Client(a.Host, cookies); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        Assert.Contains("/Admin/Personnel", MenuAddresses(MenuNavigation(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"))));
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        var adminLinks = MenuAddresses(MenuNavigation(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar")));
        Assert.DoesNotContain("/Admin/Personnel", adminLinks); Assert.Contains("/Admin/Agency", adminLinks);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/Admin/Personnel")).StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        var staffNav = MenuNavigation(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"));
        Assert.Equal(new[] { "/Admin/Dashboard", "/Admin/Calendar", "/Admin/ReservationManagement" }, MenuAddresses(staffNav));
        MenuActive(staffNav, "/Admin/Calendar", "FrontDesk");
        using (var denied = await owner.GetAsync("/Admin/RoomManagement"))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using var other = host.Client(b.Host);
        using (var replay = new HttpRequestMessage(HttpMethod.Get, "/Admin/Calendar"))
        { replay.Headers.Add("Cookie", cookies.GetCookieHeader(owner.BaseAddress!)); using var response = await other.SendAsync(replay); AssertLoginChallenge(response); }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Owner);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic menu expiry"), platform.Id);
        }
        var readOnly = await IsolatedSaasHost.PageAsync(owner, "/Admin/RoomManagement");
        Assert.Contains("data-readonly=\"true\"", readOnly);
        MenuActive(MenuNavigation(readOnly), "/Admin/RoomManagement", "Rooms");
        Assert.Contains("/Admin/Personnel", MenuAddresses(MenuNavigation(readOnly)));
        await MembershipAsync(host, a, TenantRole.Owner, false);
        using (var revoked = await owner.GetAsync("/Admin/Calendar")) AssertLoginChallenge(revoked);
        using var platformClient = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platformClient, IsolatedSaasHost.PlatformEmail);
        Assert.DoesNotContain("class=\"sidebar-nav\"", await IsolatedSaasHost.PageAsync(platformClient, "/Platform"));
        Assert.Equal(HttpStatusCode.NotFound, (await platformClient.GetAsync("/Admin/Calendar")).StatusCode);
    }
}
