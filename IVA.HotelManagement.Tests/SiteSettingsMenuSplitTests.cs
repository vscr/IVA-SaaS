using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Controllers.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Menü yeniden gruplaması (Codex panel menü incelemesi §4, 06.11.2026): Site Ayarları'nın Genel sekmesi dört ekrana bölündü.
// Eski tek İşletme Kimliği formu artık dört kartta; her kart yalnız kendi alanlarını yazar, ayar anahtarları ve kayıtlı
// değerler aynı kalır. Eski ?tab= adları yeni bölüme açılır.
public sealed class SiteSettingsMenuSplitTests
{
    private static readonly Dictionary<string, string?> Stored = new()
    {
        ["site_name"] = "Ceviz", ["business_name"] = "Ceviz Bungalow", [BusinessTypes.SettingKey] = "Hotel",
        ["site_tagline"] = "Eski slogan", ["footer_text"] = "Eski alt bilgi", ["facebook_url"] = "https://facebook.com/ceviz",
        ["youtube_url"] = "https://youtube.com/ceviz", ["google_business_url"] = "https://g.page/ceviz",
        ["google_analytics_id"] = "G-ABCDE12345", [ReservationCode.SettingKey] = "WAL", ["instagram_url"] = "https://instagram.com/ceviz",
        ["contact_address"] = "İzmir", ["contact_phone"] = "+90 555", ["contact_email"] = "info@example.test",
    };

    [Fact]
    public async Task Brand_card_writes_only_tagline_and_footer()
    {
        var (controller, settings) = Create(("tagline", " Yeni slogan "), ("footerText", "Yeni alt bilgi"), ("returnTab", "marka"));

        var back = await controller.UpdateBusinessIdentity(null, null, null, " Yeni slogan ", "Yeni alt bilgi", null, null, null, null, "marka");

        Assert.Equal("Yeni slogan", settings.Values["site_tagline"]);
        Assert.Equal("Yeni alt bilgi", settings.Values["footer_text"]);
        AssertUnchangedExcept(settings, "site_tagline", "footer_text");
        Assert.Equal("Slogan ve alt bilgi kaydedildi.", controller.TempData["SuccessMessage"]);
        Assert.Equal("/Admin/Branding", Assert.IsType<RedirectResult>(back).Url);
    }

    [Fact]
    public async Task Identity_card_writes_name_and_type_without_clearing_moved_fields()
    {
        var (controller, settings) = Create(("siteName", "Ceviz Otel"), ("businessName", "Ceviz Turizm"), ("businessType", "Hotel"), ("returnTab", "kimlik"));

        await controller.UpdateBusinessIdentity("Ceviz Otel", "Ceviz Turizm", "Hotel", null, null, null, null, null, null, "kimlik");

        Assert.Equal("Ceviz Otel", settings.Values["site_name"]);
        Assert.Equal("Ceviz Turizm", settings.Values["business_name"]);
        AssertUnchangedExcept(settings, "site_name", "business_name", BusinessTypes.SettingKey, BusinessTypes.SchemaSettingKey);
        // 16.11.2026: Tesis Kimliği ekranı kaldırıldı; eski "kimlik" sekmesi Ana Sayfa ve Marka'ya döner.
        Assert.Equal("Otel adı ve tanıtım bilgileri kaydedildi.", controller.TempData["SuccessMessage"]);
    }

    [Fact]
    public async Task Brand_card_saves_name_type_tagline_and_footer_together()
    {
        var (controller, settings) = Create(("siteName", "Ceviz Otel"), ("businessName", "Ceviz Turizm"), ("businessType", "Hotel"),
            ("tagline", "Yeni slogan"), ("footerText", "Yeni alt bilgi"), ("returnTab", "marka"));

        var back = await controller.UpdateBusinessIdentity("Ceviz Otel", "Ceviz Turizm", "Hotel", "Yeni slogan", "Yeni alt bilgi", null, null, null, null, "marka");

        Assert.Equal("Ceviz Otel", settings.Values["site_name"]);
        Assert.Equal("Ceviz Turizm", settings.Values["business_name"]);
        Assert.Equal("Yeni slogan", settings.Values["site_tagline"]);
        Assert.Equal("Yeni alt bilgi", settings.Values["footer_text"]);
        AssertUnchangedExcept(settings, "site_name", "business_name", "site_tagline", "footer_text", BusinessTypes.SettingKey, BusinessTypes.SchemaSettingKey);
        Assert.Equal("Otel adı ve tanıtım bilgileri kaydedildi.", controller.TempData["SuccessMessage"]);
        Assert.Equal("/Admin/Branding", Assert.IsType<RedirectResult>(back).Url);
    }

    [Fact]
    public void Old_property_identity_address_redirects_permanently_to_the_brand_card()
    {
        var (controller, _) = Create();
        var moved = Assert.IsType<RedirectResult>(controller.LegacyPropertyIdentity());
        Assert.True(moved.Permanent);
        Assert.Equal("/Admin/Branding#businessIdentity", moved.Url);
    }

    [Fact]
    public async Task Identity_card_still_requires_both_names()
    {
        var (controller, settings) = Create(("siteName", ""), ("businessName", "Ceviz Turizm"), ("businessType", "Hotel"), ("returnTab", "kimlik"));

        await controller.UpdateBusinessIdentity("", "Ceviz Turizm", "Hotel", null, null, null, null, null, null, "kimlik");

        AssertUnchangedExcept(settings);
        Assert.Equal("Site adı ve işletme adı zorunludur.", controller.TempData["ErrorMessage"]);
    }

    [Theory]
    [InlineData("res-2", false)]
    [InlineData(" otl ", true)]
    public async Task Reservation_prefix_card_validates_and_writes_only_the_prefix(string prefix, bool valid)
    {
        var (controller, settings) = Create(("reservationCodePrefix", prefix), ("returnTab", "kurallar"));

        await controller.UpdateBusinessIdentity(null, null, null, null, null, null, null, null, null, "kurallar", prefix);

        if (valid)
        {
            Assert.Equal(ReservationCode.NormalizePrefix(prefix), settings.Values[ReservationCode.SettingKey]);
            AssertUnchangedExcept(settings, ReservationCode.SettingKey);
            Assert.Equal("Rezervasyon numarası öneki kaydedildi.", controller.TempData["SuccessMessage"]);
        }
        else
        {
            AssertUnchangedExcept(settings);
            Assert.NotNull(controller.TempData["ErrorMessage"]);
        }
    }

    [Fact]
    public async Task Social_card_writes_all_four_links_including_instagram()
    {
        var (controller, settings) = Create(("instagramUrl", "https://instagram.com/yeni"), ("facebookUrl", ""),
            ("youtubeUrl", "https://youtube.com/yeni"), ("googleBusinessUrl", "https://g.page/yeni"), ("returnTab", "iletisim"));

        await controller.UpdateBusinessIdentity(null, null, null, null, null, "", "https://youtube.com/yeni", "https://g.page/yeni", null,
            "iletisim", instagramUrl: "https://instagram.com/yeni");

        Assert.Equal("https://instagram.com/yeni", settings.Values["instagram_url"]);
        Assert.Equal("", settings.Values["facebook_url"]);
        Assert.Equal("https://youtube.com/yeni", settings.Values["youtube_url"]);
        Assert.Equal("https://g.page/yeni", settings.Values["google_business_url"]);
        AssertUnchangedExcept(settings, "instagram_url", "facebook_url", "youtube_url", "google_business_url");
        Assert.Equal("Sosyal bağlantılar kaydedildi.", controller.TempData["SuccessMessage"]);
    }

    [Fact]
    public async Task Contact_card_without_instagram_keeps_the_stored_instagram_link()
    {
        var (controller, settings) = Create(("address", "Urla"), ("phone", "+90 532"), ("email", "otel@example.test"),
            ("whatsappNumber", "90 532"), ("mapUrl", ""), ("returnTab", "iletisim"));

        await controller.UpdateContact("Urla", "+90 532", "otel@example.test", "", null, "90 532", "iletisim");

        Assert.Equal("Urla", settings.Values["contact_address"]);
        Assert.Equal("90532", settings.Values["whatsapp_number"]);
        Assert.Equal("https://instagram.com/ceviz", settings.Values["instagram_url"]);
    }

    // 16.11.2026 (docs/GUEST_CONTACT_ABOUT.md §1): iletişim saatleri, "Nasıl gelinir" (tr/en/ar) ve "haritayı gösterme".
    [Fact]
    public async Task Contact_card_saves_hours_directions_and_the_map_switch()
    {
        var (controller, settings) = Create(("address", "Urla"), ("phone", "+90 532"), ("email", "otel@example.test"),
            ("whatsappNumber", ""), ("mapUrl", ""), ("returnTab", "iletisim"),
            ("hoursTr", " Her gün 08:00–22:00 "), ("hoursEn", ""), ("hoursAr", ""),
            ("directionsTr", "Havalimanından 20 dk.\r\nOtopark var."), ("directionsEn", "From the airport 20 min."), ("directionsAr", " "),
            ("mapDisabled", "true"));

        await controller.UpdateContact("Urla", "+90 532", "otel@example.test", "", null, "", "iletisim",
            " Her gün 08:00–22:00 ", "", "", "Havalimanından 20 dk.\r\nOtopark var.", "From the airport 20 min.", " ", mapDisabled: true);

        Assert.Equal("Her gün 08:00–22:00", settings.Values[GuestContactInfo.HoursKey("tr")]);
        Assert.Null(settings.Values[GuestContactInfo.HoursKey("en")]);
        Assert.Equal("Havalimanından 20 dk.\nOtopark var.", settings.Values[GuestContactInfo.DirectionsKey("tr")]);
        Assert.Equal("From the airport 20 min.", settings.Values[GuestContactInfo.DirectionsKey("en")]);
        Assert.Null(settings.Values[GuestContactInfo.DirectionsKey("ar")]);
        Assert.Equal("true", settings.Values[MapEmbed.DisabledKey]);

        // Kutu işaretsiz: form yalnız gizli "false" gönderir, ayar silinir.
        var (again, stored) = Create(("address", "Urla"), ("returnTab", "iletisim"), ("mapDisabled", "false"));
        stored.Values[MapEmbed.DisabledKey] = "true";
        await again.UpdateContact("Urla", "", "", "", null, "", "iletisim", mapDisabled: false);
        Assert.Null(stored.Values[MapEmbed.DisabledKey]);
        // Bu form saat/tarif alanı göndermedi: kayıtlı değerlere dokunulmadı.
        Assert.False(stored.Values.ContainsKey(GuestContactInfo.HoursKey("tr")));
    }

    [Fact]
    public async Task Contact_card_rejects_too_long_texts_without_saving_anything()
    {
        var tooLong = new string('a', GuestContactInfo.DirectionsMaxLength + 1);
        var (controller, settings) = Create(("address", "Yeni adres"), ("returnTab", "iletisim"), ("directionsTr", tooLong));

        await controller.UpdateContact("Yeni adres", "", "", "", null, "", "iletisim", directionsTr: tooLong);

        Assert.Equal("İzmir", settings.Values["contact_address"]);
        Assert.False(settings.Values.ContainsKey(GuestContactInfo.DirectionsKey("tr")));
        Assert.Contains("karakter", controller.TempData["ErrorMessage"] as string);
    }

    [Fact]
    public async Task Direct_call_without_a_form_body_keeps_the_old_write_everything_behaviour()
    {
        var (controller, settings) = Create();

        var result = Assert.IsType<RedirectResult>(
            await controller.UpdateBusinessIdentity("Ceviz", "Ceviz Bungalow", "Hotel", "S", "F", "fb", "yt", "gb", "g-abcd1234", "genel", "abc"));

        Assert.Equal("S", settings.Values["site_tagline"]);
        Assert.Equal("fb", settings.Values["facebook_url"]);
        Assert.Equal("G-ABCD1234", settings.Values["google_analytics_id"]);
        Assert.Equal(ReservationCode.NormalizePrefix("abc"), settings.Values[ReservationCode.SettingKey]);
        Assert.Equal("https://instagram.com/ceviz", settings.Values["instagram_url"]);
        // Kayıttan sonraki adres bölümü taşır; eski sekme adı yeni bölüme çevrilir (yenilemede aynı ekran açılır).
        Assert.Equal("/Admin/Branding", result.Url);
    }

    [Fact]
    public void Site_address_is_no_longer_editable_by_the_hotel()
    {
        // 16.11.2026: adres platformdan gelir (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); otel ekranlarında kayıt ucu yok.
        Assert.Null(typeof(SiteSettingsController).GetMethod("UpdateSiteBaseUrl"));
        Assert.Null(typeof(SiteSettingsController).GetField("PublishReturnTab"));
    }

    [Fact]
    public void Settings_view_posts_every_card_back_to_its_own_section_and_has_one_analytics_field()
    {
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var view = File.ReadAllText(Path.Combine(web, "Views", "Admin", "SiteSettings", "Index.cshtml"));
        foreach (var old in new[] { "value=\"genel\"", "value=\"moduller\"", "value=\"yasal\"", "data-tab=", "id=\"settingsTabs\"",
                     "name=\"googleAnalyticsId\"", "Overlay Yoğunluğu", "Site Ayarları</h1>" })
            Assert.DoesNotContain(old, view);
        foreach (var section in IVA.HotelManagement.Web.Infrastructure.AdminMenu.SettingsSections)
            Assert.Contains("@if (activeTab == \"" + section.Tab + "\")", view);
        Assert.Contains("Koyu Katman Yoğunluğu", view);
        // Google Analytics ölçüm kimliği yalnız Arama ve Google ekranında düzenlenir.
        Assert.Contains("name=\"googleAnalyticsId\"", File.ReadAllText(Path.Combine(web, "Views", "Admin", "Seo", "Index.cshtml")));
        var publish = File.ReadAllText(Path.Combine(web, "Views", "Admin", "SitePublish", "Index.cshtml"));
        Assert.DoesNotContain("id=\"siteAddress\"", publish);
        Assert.DoesNotContain("UpdateSiteBaseUrl", publish);
        Assert.DoesNotContain("UpdateSiteBaseUrl", view);

        var translations = File.ReadAllText(Path.Combine(web, "Views", "Admin", "Translation", "Index.cshtml"));
        foreach (var english in new[] { "Yeni Key", "Excel Export", "Excel Import", "Import Et" })
            Assert.DoesNotContain(english, translations);
        Assert.Contains("Yeni Metin Anahtarı", translations);
    }

    [Fact]
    public void Theme_preview_stays_visible_while_scrolling_without_changing_other_panel_pages()
    {
        // 07.11.2026: masaüstünde önizleme sütunu bütün form boyunca yapışır; telefonda altta yalnız görsel küçük kart.
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var view = File.ReadAllText(Path.Combine(web, "Views", "Admin", "SiteSettings", "Index.cshtml"));
        var tema = view[view.IndexOf("id=\"tab-tema\"", StringComparison.Ordinal)..];
        tema = tema[..tema.IndexOf("@if (activeTab == \"sirket\")", StringComparison.Ordinal)];
        Assert.Contains("table-card theme-settings-card", tema);
        Assert.Contains("class=\"theme-preview-sticky\"", tema);
        Assert.DoesNotContain("position:sticky", tema);
        // Renkler ve yazı tipleri önizlemeyle aynı satırda (önizleme sütunu kaydet düğmesinden önce kapanır).
        Assert.True(tema.IndexOf("@* FONTLAR *@", StringComparison.Ordinal) < tema.IndexOf("theme-preview-sticky", StringComparison.Ordinal));
        Assert.Contains("id=\"themePreviewDock\" aria-hidden=\"true\"", tema);

        var css = File.ReadAllText(Path.Combine(web, "wwwroot", "css", "pages", "admin-sitesettings.css"));
        Assert.Contains("body:has(.theme-settings-card) .admin-main", css);
        Assert.Contains("inset-block-start: 1rem", css);
        // Genel panel kuralları değişmedi: kırpma yalnız tema ekranına özgü sayfa stilinde.
        Assert.DoesNotContain("overflow-x: clip", File.ReadAllText(Path.Combine(web, "wwwroot", "css", "admin.css")));
        Assert.Contains("themePreviewDock", File.ReadAllText(Path.Combine(web, "wwwroot", "js", "pages", "admin-sitesettings-panel.js")));
    }

    private static void AssertUnchangedExcept(Settings settings, params string[] changed)
    {
        foreach (var (key, value) in Stored.Where(kv => !changed.Contains(kv.Key)))
            Assert.Equal(value, settings.Values.GetValueOrDefault(key));
    }

    private static (SiteSettingsController Controller, Settings Settings) Create(params (string Key, string Value)[] form)
    {
        var settings = new Settings();
        foreach (var (key, value) in Stored) settings.Values[key] = value;
        var http = new DefaultHttpContext();
        if (form.Length > 0)
        {
            http.Request.ContentType = "application/x-www-form-urlencoded";
            http.Request.Form = new FormCollection(form.ToDictionary(f => f.Key, f => new StringValues(f.Value)));
        }
        var controller = new SiteSettingsController(settings, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
        return (controller, settings);
    }

    private sealed class Settings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new();
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
