using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// İşletme türüne göre katalog başlığı ve birim (docs/GUEST_ROOM_CARDS.md §4) ve tanıtım şeridi ayarı (§5): saf kurallar.
/// HTTP turu GuestTitleDemoHttpTests'te.
/// </summary>
public sealed class LodgingUnitTextTests
{
    public static TheoryData<string, string, string, string> TypeTable()
    {
        var data = new TheoryData<string, string, string, string>();
        var expected = new Dictionary<string, (string Tr, string TrUnit, string En, string EnUnit, string Ar, string ArUnit)>
        {
            [BusinessTypes.Hotel] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.BoutiqueHotel] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.Resort] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.Pension] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.Hostel] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.Other] = ("Odalarımız", "oda", "Our Rooms", "room", "غرفنا", "غرفة"),
            [BusinessTypes.Bungalow] = ("Bungalovlarımız", "bungalov", "Our Bungalows", "bungalow", "البنغالوهات لدينا", "بنغالو"),
            [BusinessTypes.Villa] = ("Villalarımız", "villa", "Our Villas", "villa", "فللنا", "فيلا"),
            [BusinessTypes.Apart] = ("Dairelerimiz", "daire", "Our Apartments", "apartment", "شققنا", "شقة"),
            [BusinessTypes.Camping] = ("Konaklama seçeneklerimiz", "birim", "Our Accommodation Options", "unit", "خيارات الإقامة لدينا", "وحدة"),
        };
        Assert.Equal(BusinessTypes.All.Select(o => o.Value).OrderBy(v => v), expected.Keys.OrderBy(v => v));
        foreach (var (type, e) in expected)
        {
            data.Add(type, "tr", e.Tr, e.TrUnit);
            data.Add(type, "en", e.En, e.EnUnit);
            data.Add(type, "ar", e.Ar, e.ArUnit);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(TypeTable))]
    public void Every_type_and_language_has_its_title_and_unit(string type, string lang, string title, string unit)
    {
        // Çeviri satırı yokken seed tablosu (yedek) ...
        var fromDefaults = LodgingUnitText.Resolve(type, lang, null);
        Assert.Equal(title, fromDefaults.Title);
        Assert.Equal(unit, fromDefaults.Unit);
        Assert.Equal(title, fromDefaults.Label("rooms.title", "x"));
        Assert.Equal(title, fromDefaults.Label("home.rooms.title", "x"));
        Assert.Equal(title, fromDefaults.Label("nav.rooms", "x"));

        // ... ve seed'in yazdığı çeviri satırları (otelin hiç dokunmadığı hal) aynı sonucu verir.
        var slug = LodgingUnitText.Slug(type);
        var seeded = Seeded(lang);
        var fromRows = LodgingUnitText.Resolve(type, lang, seeded);
        Assert.Equal(title, fromRows.Label("rooms.title", seeded["rooms.title"]));
        Assert.Equal(unit, fromRows.Unit);
        Assert.Equal(title, seeded[LodgingUnitText.TitleKey(slug)]);
        Assert.Equal(unit, seeded[LodgingUnitText.UnitKey(slug)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Motel")]
    [InlineData("hotel")]
    public void Unknown_or_empty_type_is_rooms(string? type)
    {
        var labels = LodgingUnitText.Resolve(type, "tr", Seeded("tr"));
        Assert.Equal("hotel", labels.Slug);
        Assert.Equal("Odalarımız", labels.Title);
        Assert.True(labels.IsRoomUnit);
        // Oda türlerinde sihirbaz metinleri olduğu gibi kalır.
        Assert.Equal("Oda Seçimi", labels.Label("wizard.step_rooms", "Oda Seçimi"));
        Assert.False(labels.Labels.ContainsKey("wizard.step_rooms"));
        Assert.Null(labels.ResultCountOne);
    }

    [Fact]
    public void Slugs_are_unique_and_case_insensitive()
    {
        Assert.Equal(10, LodgingUnitText.Slugs.Distinct().Count());
        Assert.Equal("bungalow", LodgingUnitText.Slug("BUNGALOW"));
        Assert.Equal("other", LodgingUnitText.Slug("LodgingBusiness"));
        Assert.Equal("boutique_hotel", LodgingUnitText.Slug("BoutiqueHotel"));
    }

    [Fact]
    public void Hotel_override_of_the_generic_title_wins_per_key_and_language()
    {
        var tr = Seeded("tr");
        tr["rooms.title"] = "Kulübelerimiz";                // otel çeviri ekranında genel başlığı değiştirdi
        var labels = LodgingUnitText.Resolve(BusinessTypes.Bungalow, "tr", tr);
        Assert.Equal("Kulübelerimiz", labels.Label("rooms.title", tr["rooms.title"]));
        // Değiştirilmeyen anahtarlar türün başlığını alır.
        Assert.Equal("Bungalovlarımız", labels.Label("home.rooms.title", tr["home.rooms.title"]));
        Assert.Equal("Bungalovlarımız", labels.Label("nav.rooms", tr["nav.rooms"]));

        // Otel türe özgü anahtarı değiştirdiyse o metin kullanılır.
        tr["rooms.title.bungalow"] = "Kulübe evlerimiz";
        tr["rooms.unit.bungalow"] = "kulübe";
        labels = LodgingUnitText.Resolve(BusinessTypes.Bungalow, "tr", tr);
        Assert.Equal("Kulübe evlerimiz", labels.Label("home.rooms.title", "x"));
        Assert.Equal("{0} kulübe", labels.Label("wizard.result_count", "x"));
        Assert.Equal("Kulübeler", labels.Label("wizard.rooms", "x"));

        // Otel türünde de: genel başlık değişmişse o (Hotel türünde tür başlığı seed ile aynı).
        var en = Seeded("en");
        en["nav.rooms"] = "Rooms & Suites";
        labels = LodgingUnitText.Resolve(BusinessTypes.Hotel, "en", en);
        Assert.Equal("Rooms & Suites", labels.Label("nav.rooms", en["nav.rooms"]));
        Assert.Equal("Our Rooms", labels.Label("rooms.title", en["rooms.title"]));

        // Boş değer "değiştirilmiş" sayılmaz; seed ile aynı değer de.
        Assert.False(LodgingUnitText.IsCustomized("rooms.title", "tr", ""));
        Assert.False(LodgingUnitText.IsCustomized("rooms.title", "tr", " Odalarımız "));
        Assert.True(LodgingUnitText.IsCustomized("rooms.title", "ar", "غرف الفندق"));
    }

    [Fact]
    public void Wizard_counters_and_buttons_use_the_unit_unless_the_hotel_wrote_its_own_text()
    {
        var tr = LodgingUnitText.Resolve(BusinessTypes.Bungalow, "tr", Seeded("tr"));
        Assert.False(tr.IsRoomUnit);
        Assert.Equal("Bungalov Seçimi", tr.Label("wizard.step_rooms", "x"));
        Assert.Equal("{0} bungalov", tr.Label("wizard.result_count", "x"));
        Assert.Equal("{0} bungalov", tr.Label("wizard.rooms_count", "x"));
        Assert.Equal("{0} bungalov", tr.Label("payment.summary_rooms", "x"));
        Assert.Equal("Bungalovlar", tr.Label("wizard.rooms", "x"));
        Assert.Equal("Bungalovu seç", tr.Label("wizard.select_room", "x"));
        Assert.Equal("Bu bungalovu seç", tr.Label("wizard.select_this_room", "x"));

        var villa = LodgingUnitText.Resolve(BusinessTypes.Villa, "tr", Seeded("tr"));
        Assert.Equal("Bu villayı seç", villa.Label("wizard.select_this_room", "x"));
        Assert.Equal("Villalar", villa.Label("wizard.rooms", "x"));
        var apart = LodgingUnitText.Resolve(BusinessTypes.Apart, "tr", Seeded("tr"));
        Assert.Equal("Daire Seçimi", apart.Label("wizard.step_rooms", "x"));
        Assert.Equal("Daireler", apart.Label("wizard.rooms", "x"));
        Assert.Equal("Bu daireyi seç", apart.Label("wizard.select_this_room", "x"));
        var camp = LodgingUnitText.Resolve(BusinessTypes.Camping, "tr", Seeded("tr"));
        Assert.Equal("Birimler", camp.Label("wizard.rooms", "x"));
        Assert.Equal("Bu birimi seç", camp.Label("wizard.select_this_room", "x"));

        var en = LodgingUnitText.Resolve(BusinessTypes.Apart, "en", Seeded("en"));
        Assert.Equal("Apartment Selection", en.Label("wizard.step_rooms", "x"));
        Assert.Equal("{0} apartments", en.Label("wizard.result_count", "x"));
        Assert.Equal("{0} apartment", en.ResultCountOne);
        Assert.Equal("Apartments", en.Label("wizard.rooms", "x"));
        Assert.Equal("Select this apartment", en.Label("wizard.select_this_room", "x"));

        var ar = LodgingUnitText.Resolve(BusinessTypes.Villa, "ar", Seeded("ar"));
        Assert.Equal("اختيار الفيلا", ar.Label("wizard.step_rooms", "x"));
        Assert.Equal("{0} فلل", ar.Label("wizard.rooms_count", "x"));
        Assert.Equal("الفلل", ar.Label("wizard.rooms", "x"));
        Assert.Equal("اختر الفيلا", ar.Label("wizard.select_room", "x"));

        // Otel sayaç metnini kendisi yazdıysa dokunulmaz; tekil şablon da verilmez.
        var custom = Seeded("tr");
        custom["wizard.result_count"] = "{0} seçenek";
        var kept = LodgingUnitText.Resolve(BusinessTypes.Bungalow, "tr", custom);
        Assert.Equal("{0} seçenek", kept.Label("wizard.result_count", custom["wizard.result_count"]));
        Assert.Null(kept.ResultCountOne);
        Assert.Equal("Bungalov Seçimi", kept.Label("wizard.step_rooms", "x"));
    }

    [Fact]
    public void Language_outside_the_seed_keeps_the_generic_texts_unless_the_type_key_exists()
    {
        var de = new Dictionary<string, string> { ["rooms.title"] = "Unsere Zimmer", ["wizard.step_rooms"] = "Zimmerwahl" };
        var labels = LodgingUnitText.Resolve(BusinessTypes.Bungalow, "de", de);
        Assert.Equal("Unsere Zimmer", labels.Label("rooms.title", de["rooms.title"]));
        Assert.Equal("Zimmerwahl", labels.Label("wizard.step_rooms", de["wizard.step_rooms"]));

        de["rooms.title.bungalow"] = "Unsere Bungalows";
        Assert.Equal("Unsere Bungalows", LodgingUnitText.Resolve(BusinessTypes.Bungalow, "de", de).Label("rooms.title", "x"));
    }

    [Theory]
    [InlineData("bungalov", "bungalovlar", "bungalovu")]
    [InlineData("villa", "villalar", "villayı")]
    [InlineData("daire", "daireler", "daireyi")]
    [InlineData("birim", "birimler", "birimi")]
    [InlineData("oda", "odalar", "odayı")]
    [InlineData("kulübe", "kulübeler", "kulübeyi")]
    [InlineData("çadır", "çadırlar", "çadırı")]
    [InlineData("ev", "evler", "evi")]
    public void Turkish_suffixes_follow_vowel_harmony(string word, string plural, string accusative)
    {
        Assert.Equal(plural, LodgingUnitText.TurkishPlural(word));
        Assert.Equal(accusative, LodgingUnitText.TurkishAccusative(word));
    }

    [Theory]
    [InlineData("bungalow", "bungalows")]
    [InlineData("unit", "units")]
    [InlineData("villa", "villas")]
    [InlineData("cabin", "cabins")]
    [InlineData("lodge", "lodges")]
    [InlineData("beach house", "beach houses")]
    [InlineData("glass box", "glass boxes")]
    [InlineData("country", "countries")]
    [InlineData("day", "days")]
    public void English_plural(string word, string plural) => Assert.Equal(plural, LodgingUnitText.EnglishPlural(word));

    [Fact]
    public void Generic_defaults_match_the_translation_seed()
    {
        var src = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Infrastructure", "Data", "LanguageSeedData.cs"));
        foreach (var (key, byLang) in LodgingUnitText.GenericDefaults)
        {
            var tri = $"Tri(\"{key}\", \"{byLang["tr"]}\", \"{byLang["en"]}\", \"{byLang["ar"]}\"";
            var initial = byLang.All(p => src.Contains($"T({p.Key}.Id, \"{key}\", \"{p.Value}\""));
            Assert.True(src.Contains(tri) || initial, $"seed metni farklı: {key}");
        }
        // Tür anahtarları seed'de LodgingUnitText.Defaults'tan yazılır (tek kaynak).
        Assert.Contains("LodgingUnitText.TitleKey(slug)", src);
        Assert.Contains("LodgingUnitText.UnitKey(slug)", src);
    }

    private static Dictionary<string, string> Seeded(string lang)
    {
        var rows = LodgingUnitText.GenericDefaults.ToDictionary(p => p.Key, p => p.Value[lang]);
        foreach (var slug in LodgingUnitText.Slugs)
        {
            rows[LodgingUnitText.TitleKey(slug)] = LodgingUnitText.Defaults[lang][slug].Title;
            rows[LodgingUnitText.UnitKey(slug)] = LodgingUnitText.Defaults[lang][slug].Unit;
        }
        return rows;
    }

    // ---------------------------------------------------------------- tanıtım şeridi

    [Fact]
    public void Demo_notice_is_on_only_with_one_and_texts_fall_back_per_language()
    {
        Assert.False(SiteDemoNotice.IsOn(new Dictionary<string, string?>()));
        Assert.False(SiteDemoNotice.IsOn(new Dictionary<string, string?> { ["site_demo_notice"] = "" }));
        Assert.False(SiteDemoNotice.IsOn(new Dictionary<string, string?> { ["site_demo_notice"] = "true" }));
        Assert.True(SiteDemoNotice.IsOn(new Dictionary<string, string?> { ["site_demo_notice"] = " 1 " }));

        var settings = new Dictionary<string, string?> { ["site_demo_notice"] = "1", ["site_demo_notice_text_en"] = "  Sample site  " };
        Assert.Equal("Bu bir tanıtım sitesidir. Rezervasyonlar gerçek değildir, ödeme alınmaz.", SiteDemoNotice.Text(settings, "tr"));
        Assert.Equal("Sample site", SiteDemoNotice.Text(settings, "en"));
        Assert.Equal(SiteDemoNotice.DefaultText("ar"), SiteDemoNotice.Text(settings, "ar"));
        Assert.Equal(SiteDemoNotice.DefaultText("en"), SiteDemoNotice.Text(settings, "de"));

        Assert.Null(SiteDemoNotice.NormalizeText("   "));
        Assert.Equal("x", SiteDemoNotice.NormalizeText(" x "));
        Assert.Throws<ArgumentException>(() => SiteDemoNotice.NormalizeText(new string('a', SiteDemoNotice.MaxTextLength + 1)));
    }

    [Theory]
    [InlineData("site_demo_notice")]
    [InlineData("SITE_DEMO_NOTICE")]
    [InlineData("site_demo_notice_text_tr")]
    [InlineData("site_demo_notice_text_xx")]
    public async Task Hotel_panel_settings_service_refuses_the_demo_keys(string key)
    {
        Assert.True(SiteDemoNotice.IsPlatformKey(key));
        var service = new SiteSettingService(null!);   // red veritabanına dokunmadan önce
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SetValueAsync(key, "1"));
    }

    [Fact]
    public void Other_keys_are_not_platform_only() => Assert.False(SiteDemoNotice.IsPlatformKey("site_name"));
}
