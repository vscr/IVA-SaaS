using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// İletişim ve Hakkımızda sayfalarının ortak verisi (docs/GUEST_CONTACT_ABOUT.md): harita adresten anahtarsız yedeğe düşer,
/// kayıtlı embed adresi korunur; yalnız girilmiş bilgi döner (boş = null); dil metni yoksa Türkçe metin işaretli gelir.
/// </summary>
public sealed class GuestContactInfoTests
{
    private const string Embed = "https://www.google.com/maps/embed?pb=!1m18!2d27.1428!3d38.4237";

    // ---------------------------------------------------------------- harita

    [Fact]
    public void Address_only_falls_back_to_a_keyless_address_map_in_the_page_language()
    {
        var map = MapEmbed.ForGuestSite(null, "  Örnek Mah. 1, Fethiye ", disabled: false, lang: "en");

        Assert.NotNull(map);
        Assert.True(map.FromAddress);
        Assert.Equal("https://maps.google.com/maps?q=%C3%96rnek%20Mah.%201%2C%20Fethiye&hl=en&output=embed", map.EmbedUrl);
        Assert.True(MapEmbed.IsEmbedUrl(map.EmbedUrl));            // aynı doğrulamadan geçer (https, Google, output=embed)
        Assert.DoesNotContain("key=", map.EmbedUrl);
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=%C3%96rnek%20Mah.%201%2C%20Fethiye", map.OpenUrl);
    }

    [Fact]
    public void Stored_embed_wins_over_the_address_and_keeps_its_coordinates_link()
    {
        var map = MapEmbed.ForGuestSite(Embed, "Fethiye", disabled: false, lang: "tr");

        Assert.NotNull(map);
        Assert.False(map.FromAddress);
        Assert.Equal(Embed, map.EmbedUrl);
        Assert.Equal("https://www.google.com/maps/search/?api=1&query=38.4237%2C27.1428", map.OpenUrl);
    }

    [Fact]
    public void Legacy_share_link_shows_the_address_map_and_opens_the_share_link()
    {
        const string share = "https://maps.app.goo.gl/AbCdEf123";

        var map = MapEmbed.ForGuestSite(share, "Fethiye", disabled: false);

        Assert.NotNull(map);
        Assert.Equal("https://maps.google.com/maps?q=Fethiye&output=embed", map.EmbedUrl);
        Assert.Equal(share, map.OpenUrl);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "   ", false)]
    [InlineData("https://maps.app.goo.gl/x", null, false)]   // eski paylaşım bağlantısı, adres yok
    [InlineData(Embed, "Fethiye", true)]                       // otel haritayı kapattı
    [InlineData(null, "Kurgusal Demo Adası", true)]
    public void No_map_without_data_or_when_the_hotel_turned_it_off(string? stored, string? address, bool disabled) =>
        Assert.Null(MapEmbed.ForGuestSite(stored, address, disabled));

    [Theory]
    [InlineData("true", true)]
    [InlineData(" TRUE ", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Disabled_flag_reads_only_true(string? value, bool expected) =>
        Assert.Equal(expected, MapEmbed.IsDisabled(value));

    [Fact]
    public void Old_helpers_keep_their_behaviour()
    {
        // Oda sayfası ve JSON-LD eski yardımcıları kullanıyor; boş ayarda harita/bağlantı üretmezler.
        Assert.Null(MapEmbed.EmbedUrlFor("", "Alsancak"));
        Assert.Null(MapEmbed.OpenUrlFor(null, "Alsancak"));
        Assert.Equal("https://maps.google.com/maps?q=Alsancak%20Izmir&output=embed",
            MapEmbed.EmbedUrlFor("https://maps.app.goo.gl/AbCdEf123", "Alsancak Izmir"));
    }

    [Fact]
    public void Map_language_parameter_accepts_only_two_lowercase_letters()
    {
        Assert.Contains("&hl=ar&", MapEmbed.AddressEmbedUrl("X", "ar"));
        Assert.DoesNotContain("hl=", MapEmbed.AddressEmbedUrl("X", "en\"><script>"));
        Assert.DoesNotContain("hl=", MapEmbed.AddressEmbedUrl("X", null));
    }

    // ---------------------------------------------------------------- iletişim bilgisi

    [Fact]
    public void Empty_settings_give_no_blocks()
    {
        var info = GuestContactInfo.FromSettings(new Dictionary<string, string?>
        {
            ["contact_address"] = " ", ["contact_phone"] = "", ["whatsapp_number"] = "", ["instagram_url"] = "",
            [StayPolicy.CheckInTimeKey] = "", ["contact_hours_tr"] = "  "
        }, "tr");

        Assert.Null(info.Address);
        Assert.Null(info.Phone);
        Assert.Null(info.Email);
        Assert.Null(info.WhatsAppDigits);
        Assert.Empty(info.Social);
        Assert.Null(info.Hours);
        Assert.Null(info.Directions);
        Assert.Null(info.StayTimes);   // 15:00/11:00 varsayılanı tanıtım sayfalarında bilgi sayılmaz
        Assert.Null(info.Map);
    }

    [Fact]
    public void Filled_settings_are_read_cleaned_and_validated()
    {
        var info = GuestContactInfo.FromSettings(new Dictionary<string, string?>
        {
            ["contact_address"] = "Fethiye",
            ["contact_phone"] = "+90 (532) 111-22-33",
            ["contact_email"] = " otel@example.test ",
            ["whatsapp_number"] = "90 532 111 22 33",
            ["instagram_url"] = "https://instagram.com/otel",
            ["facebook_url"] = "javascript:alert(1)",
            ["youtube_url"] = "youtube.com/otel",                 // şemasız: bağlantı olmaz
            ["google_business_url"] = "https://g.page/otel",
            [StayPolicy.CheckInTimeKey] = "14:00",
        }, "tr");

        Assert.Equal("Fethiye", info.Address);
        Assert.Equal("+905321112233", info.PhoneDial);
        Assert.Equal("otel@example.test", info.Email);
        Assert.Equal("905321112233", info.WhatsAppDigits);
        Assert.Equal("+905321112233", info.WhatsAppDisplay);
        Assert.Equal(new[] { "instagram", "google" }, info.Social.Select(s => s.Kind));
        Assert.Equal(new GuestStayTimes("14:00", null), info.StayTimes);
        Assert.NotNull(info.Map);
        Assert.True(info.Map.FromAddress);
    }

    [Fact]
    public void Language_text_falls_back_to_turkish_and_says_so()
    {
        var settings = new Dictionary<string, string?>
        {
            [GuestContactInfo.HoursKey("tr")] = "Her gün 08:00–22:00",
            [GuestContactInfo.HoursKey("en")] = "",
            [GuestContactInfo.DirectionsKey("tr")] = "Havalimanından 20 dk.\r\n\r\n  Otopark ücretsiz. ",
            [GuestContactInfo.DirectionsKey("ar")] = "من المطار 20 دقيقة",
        };

        var tr = GuestContactInfo.FromSettings(settings, "tr");
        Assert.Equal(new LocalizedText("Her gün 08:00–22:00", null), tr.Hours);
        Assert.Equal(new[] { "Havalimanından 20 dk.", "Otopark ücretsiz." }, tr.Directions!.Lines);

        var en = GuestContactInfo.FromSettings(settings, "en");
        Assert.Equal("tr", en.Hours!.FallbackLanguage);
        Assert.Equal("tr", en.Directions!.FallbackLanguage);

        var ar = GuestContactInfo.FromSettings(settings, "ar");
        Assert.Equal(new LocalizedText("من المطار 20 دقيقة", null), ar.Directions);
    }

    // ---------------------------------------------------------------- Hakkımızda ve metinler

    [Theory]
    [InlineData("hakkimizda", PageType.Content, null, true)]
    [InlineData("About-Us", PageType.Content, null, true)]
    [InlineData("hakkimizda", PageType.Gallery, null, false)]
    [InlineData("hakkimizda", PageType.Content, LegalDrafts.Privacy, false)]
    [InlineData("ulasim", PageType.Content, null, false)]
    [InlineData("gizlilik-politikasi", PageType.Content, null, false)]
    public void Only_the_about_content_page_gets_the_automatic_sections(string slug, PageType type, string? legal, bool expected) =>
        Assert.Equal(expected, AboutPage.Applies(slug, type, legal));

    [Fact]
    public void New_texts_have_three_languages_and_the_hotel_translation_wins()
    {
        Assert.All(GuestInfoText.Defaults, kv =>
        {
            Assert.False(string.IsNullOrWhiteSpace(kv.Value.Tr));
            Assert.False(string.IsNullOrWhiteSpace(kv.Value.En));
            Assert.False(string.IsNullOrWhiteSpace(kv.Value.Ar));
        });

        Assert.Equal("Plan your stay", GuestInfoText.Get(new FakeT("en", []), "contact.book_title"));
        Assert.Equal("خطّط لإقامتك", GuestInfoText.Get(new FakeT("ar", []), "contact.book_title"));
        Assert.Equal("Tatilinizi planlayın",
            GuestInfoText.Get(new FakeT("tr", new() { ["contact.book_title"] = "Tatilinizi planlayın" }), "contact.book_title"));
        Assert.Equal("Location", GuestInfoText.LocationHeading(new FakeT("en", [])));
        Assert.Equal("Yerimiz", GuestInfoText.LocationHeading(new FakeT("tr", new() { ["rooms.location"] = "Yerimiz" })));
    }

    private sealed class FakeT(string lang, Dictionary<string, string> values) : ITranslator
    {
        public string this[string key] => values.TryGetValue(key, out var v) ? v : $"[{key}]";
        public string Lang => lang;
        public bool IsRtl => lang == "ar";
        public string NativeName => lang;
        public string FlagIcon => "";
        public string Url(string path) => path;
    }
}
