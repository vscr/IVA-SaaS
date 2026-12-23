using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// docs/GUEST_ROOM_CARDS.md P1: işletme türüne göre katalog başlığı (§4) ve tanıtım şeridi (§5). Kaynak denetimleri her
/// koşuda; HTTP turu yerel PostgreSQL ile (IVA_RUN_SQL_TESTS=1).
/// </summary>
public sealed class GuestTitleDemoHttpTests
{
    private static string Web(params string[] parts) =>
        File.ReadAllText(Path.Combine([IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web", .. parts]));

    // ---------------------------------------------------------------- kaynak denetimleri

    [Fact]
    public void StripIsInBothGuestLayoutsAboveTheMenuAndUsesThemeColours()
    {
        var layout = Web("Views", "Shared", "_Layout.cshtml");
        Assert.True(layout.IndexOf("<partial name=\"_DemoNotice\"", StringComparison.Ordinal)
                    < layout.IndexOf("<partial name=\"_SiteHeader\"", StringComparison.Ordinal));
        var booking = Web("Views", "Shared", "_BookingLayout.cshtml");
        Assert.True(booking.IndexOf("<partial name=\"_DemoNotice\"", StringComparison.Ordinal)
                    < booking.IndexOf("<header class=\"rw-topbar\"", StringComparison.Ordinal));

        var css = Web("wwwroot", "css", "site.css");
        var block = css[css.IndexOf("TANITIM (DEMO) ŞERİDİ", StringComparison.Ordinal)..];
        Assert.Contains("background-color: var(--iva-accent);", block);
        Assert.Contains("color: var(--iva-accent-ink);", block);
        Assert.DoesNotContain("position: sticky", block);
        Assert.DoesNotContain("position: fixed", block);
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{6}\b", block);
        // Sabit menü şeridin altından başlar (site.js değişkeni günceller).
        Assert.Contains("inset-block-start: var(--site-header-top, 0px);", Web("wwwroot", "css", "site-header.css"));
        // E-posta ve PDF şablonlarına girmez.
        foreach (var service in new[] { "ReservationNotificationService.cs", "ReservationPdfService.cs" })
            Assert.DoesNotContain("DemoNotice", File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Application", "Services", service)));
    }

    // ---------------------------------------------------------------- HTTP

    private sealed record Hotel(Guid Id, string Host, string Email);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string slug, string? businessType = null)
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
        if (businessType != null) await settings.SetValueAsync(BusinessTypes.SettingKey, businessType);
        return new Hotel(result.Tenant.Id, slug + ".localhost", email);
    }

    private static async Task SaveTranslationAsync(IsolatedSaasHost host, Hotel hotel, string lang, string key, string value)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var language = await db.Languages.SingleAsync(l => l.Code == lang);
        var saved = await scope.ServiceProvider.GetRequiredService<ITranslationService>().SaveTranslationAsync(language.Id, key, value, "rooms");
        Assert.True(saved.Success, saved.Error);
    }

    private static async Task<string?> SettingAsync(IsolatedSaasHost host, Hotel hotel, string key)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync(key);
    }

    private static async Task<string> Page(HttpClient client, string path) =>
        WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, path));

    private static string SectionTag(string home) =>
        Regex.Match(home, "<section class=\"rooms-section\" id=\"rooms\">.*?<span class=\"section-tag\">([^<]*)</span>", RegexOptions.Singleline).Groups[1].Value;

    private static string Breadcrumb(string page) =>
        Regex.Match(page, "<nav class=\"page-breadcrumb\">.*?<span>([^<]*)</span>", RegexOptions.Singleline).Groups[1].Value;

    private static string NavRooms(string page, string href) =>
        Regex.Match(page, $"<a class=\"site-nav-link\" href=\"{Regex.Escape(href)}\"[^>]*>([^<]*)</a>").Groups[1].Value;

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BungalowHotelShowsItsCatalogTitleAndUnitAndTheHotelOwnTitleWins()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var bungalow = await SeedAsync(host, "title-bungalow", BusinessTypes.Bungalow);
        var hotel = await SeedAsync(host, "title-hotel");
        using var guest = host.Client(bungalow.Host);

        var home = await Page(guest, "/");
        Assert.Equal("Bungalovlarımız", SectionTag(home));
        Assert.Equal("Bungalovlarımız", NavRooms(home, "/Room"));

        var rooms = await Page(guest, "/Room");
        Assert.Equal("Bungalovlarımız", Breadcrumb(rooms));
        Assert.Matches("<title>Bungalovlarımız - ", rooms);

        var en = await Page(guest, "/en/Room");
        Assert.Equal("Our Bungalows", Breadcrumb(en));
        Assert.Equal("Our Bungalows", NavRooms(en, "/en/Room"));
        var ar = await Page(guest, "/ar");
        Assert.Equal("البنغالوهات لدينا", SectionTag(ar));

        // Sihirbaz: adım adı ve sayaç birimle.
        var wizard = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.Contains("Bungalov Seçimi", WebUtility.HtmlDecode(wizard));
        var labels = IsolatedSaasHost.WizardConfig(wizard).GetProperty("s");
        Assert.Equal("{0} bungalov", labels.GetProperty("resultCount").GetString());
        var wizardEn = await IsolatedSaasHost.PageAsync(guest, "/en/Reservation/Create");
        var englishLabels = IsolatedSaasHost.WizardConfig(wizardEn).GetProperty("s");
        Assert.Equal("{0} bungalows", englishLabels.GetProperty("resultCount").GetString());
        Assert.Equal("{0} bungalow", englishLabels.GetProperty("resultCountOne").GetString());

        // Otel türü değişmeyen otel: bugünkü metinler aynen.
        using var hotelGuest = host.Client(hotel.Host);
        var hotelHome = await Page(hotelGuest, "/");
        Assert.Equal("Odalarımız", SectionTag(hotelHome));
        Assert.Equal("Odalarımız", Breadcrumb(await Page(hotelGuest, "/Room")));
        var hotelWizard = await IsolatedSaasHost.PageAsync(hotelGuest, "/Reservation/Create");
        var hotelLabels = IsolatedSaasHost.WizardConfig(hotelWizard).GetProperty("s");
        Assert.Equal("{0} oda", hotelLabels.GetProperty("resultCount").GetString());
        Assert.Equal("", hotelLabels.GetProperty("resultCountOne").GetString());

        // Otel çeviri ekranında genel başlığı değiştirirse o kazanır (yalnız o anahtar ve o dilde).
        await SaveTranslationAsync(host, bungalow, "tr", "rooms.title", "Kulübelerimiz");
        rooms = await Page(guest, "/Room");
        Assert.Equal("Kulübelerimiz", Breadcrumb(rooms));
        Assert.Equal("Bungalovlarımız", SectionTag(await Page(guest, "/")));
        Assert.Equal("Our Bungalows", Breadcrumb(await Page(guest, "/en/Room")));

        // Türe özgü anahtar da panelden düzenlenebilir.
        await SaveTranslationAsync(host, bungalow, "tr", "rooms.title.bungalow", "Ahşap evlerimiz");
        Assert.Equal("Ahşap evlerimiz", SectionTag(await Page(guest, "/")));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OnlyThePlatformTurnsTheDemoStripOnAndItShowsInBothLayouts()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await SeedAsync(host, "demo-strip");
        using var guest = host.Client(hotel.Host);

        // Kapalı: şerit hiçbir yerde yok.
        Assert.DoesNotContain("data-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/"));
        Assert.DoesNotContain("data-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));
        Assert.DoesNotContain("has-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/Room"));

        // Platform otel detayında kart; antiforgery ile açılır.
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{hotel.Id}";
        var page = await Page(platform, detail);
        Assert.Contains("id=\"tanitim\"", page);
        Assert.Contains($"action=\"/Platform/{hotel.Id}/DemoNotice\"", page);
        Assert.Contains("Kapalı", Between(page, "id=\"tanitim\"", "</section>"));

        using (var noToken = await platform.PostAsync(detail + "/DemoNotice", new FormUrlEncodedContent(new Dictionary<string, string> { ["enabled"] = "true" })))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        Assert.Null(await SettingAsync(host, hotel, SiteDemoNotice.EnabledKey));

        using (var on = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/DemoNotice", new() { ["enabled"] = "true", ["textEn"] = " Sample site only " }))
        {
            Assert.Equal(HttpStatusCode.Redirect, on.StatusCode);
            Assert.EndsWith("#tanitim", on.Headers.Location!.OriginalString);
        }
        Assert.Equal("1", await SettingAsync(host, hotel, SiteDemoNotice.EnabledKey));
        Assert.Equal("Sample site only", await SettingAsync(host, hotel, SiteDemoNotice.TextKey("en")));
        Assert.Contains("Açık", Between(await Page(platform, detail), "id=\"tanitim\"", "</section>"));

        // Açık: ana sayfa, oda listesi (_Layout) ve sihirbaz (_BookingLayout); şerit menünün üstünde, role="note".
        var home = await Page(guest, "/");
        Assert.Contains("<body class=\"has-demo-notice\">", home);
        var strip = Regex.Match(home, "<div class=\"site-demo-notice\" role=\"note\" data-demo-notice>.*?</div>\\s*</div>", RegexOptions.Singleline).Value;
        Assert.Contains("Bu bir tanıtım sitesidir. Rezervasyonlar gerçek değildir, ödeme alınmaz.", strip);
        Assert.True(home.IndexOf("data-demo-notice", StringComparison.Ordinal) < home.IndexOf("<header class=\"site-header", StringComparison.Ordinal));
        Assert.Contains("data-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/Room"));
        var wizard = await Page(guest, "/Reservation/Create");
        Assert.True(wizard.IndexOf("data-demo-notice", StringComparison.Ordinal) is > 0 and var at
                    && at < wizard.IndexOf("<header class=\"rw-topbar\"", StringComparison.Ordinal));
        Assert.Contains("Sample site only", await Page(guest, "/en/Reservation/Create"));
        var arabic = await Page(guest, "/ar");
        Assert.Contains("<body class=\"rtl has-demo-notice\">", arabic);
        Assert.Contains(SiteDemoNotice.DefaultText("ar"), arabic);

        // Otel sahibi panelde görür ama değiştiremez: platform adresi otel adresinde yok, ayar servisi reddeder.
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var publish = await Page(owner, "/Admin/SitePublish");
        Assert.Contains("id=\"demoNoticeState\"", publish);
        Assert.Contains("Sitenizde tanıtım şeridi açık (platform tarafından)", publish);
        using (var refused = await owner.PostAsync(detail + "/DemoNotice", new FormUrlEncodedContent(new Dictionary<string, string> { ["enabled"] = "false" })))
        {
            Assert.False(refused.IsSuccessStatusCode);
            Assert.DoesNotContain("#tanitim", refused.Headers.Location?.OriginalString ?? "");
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(SiteDemoNotice.EnabledKey, null));
        }
        Assert.Equal("1", await SettingAsync(host, hotel, SiteDemoNotice.EnabledKey));

        // Oturumu olmayan platform isteği: giriş gerekir, ayar değişmez.
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using (var denied = await anonymous.PostAsync(detail + "/DemoNotice", new FormUrlEncodedContent(new Dictionary<string, string> { ["enabled"] = "false" })))
            Assert.False(denied.IsSuccessStatusCode);
        Assert.Equal("1", await SettingAsync(host, hotel, SiteDemoNotice.EnabledKey));

        // Uzun metin reddedilir, şerit açık kalır.
        using (var tooLong = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/DemoNotice", new() { ["enabled"] = "true", ["textTr"] = new string('a', SiteDemoNotice.MaxTextLength + 1) }))
            Assert.Equal(HttpStatusCode.OK, tooLong.StatusCode);
        Assert.Null(await SettingAsync(host, hotel, SiteDemoNotice.TextKey("tr")));

        // Kapatma: anahtar boşalır, şerit ve panel notu kalkar.
        using (var off = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/DemoNotice", new() { ["textEn"] = "" }))
            Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
        Assert.Null(await SettingAsync(host, hotel, SiteDemoNotice.EnabledKey));
        Assert.Null(await SettingAsync(host, hotel, SiteDemoNotice.TextKey("en")));
        Assert.DoesNotContain("data-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/"));
        Assert.DoesNotContain("data-demo-notice", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));
        Assert.DoesNotContain("id=\"demoNoticeState\"", await IsolatedSaasHost.PageAsync(owner, "/Admin/SitePublish"));
    }

    private static string Between(string html, string start, string end)
    {
        var from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, start);
        var to = html.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, end);
        return html[from..to];
    }
}
