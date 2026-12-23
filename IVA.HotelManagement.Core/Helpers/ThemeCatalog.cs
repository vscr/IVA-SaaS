namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Açık mod paleti (otelin düzenleyebildiği 7 renk).</summary>
public sealed record ThemePalette(string Primary, string Accent, string Bg, string Surface, string Text, string Muted, string Border);

/// <summary>
/// Koyu mod paleti; otel düzenlemez, temadan gelir (karar §12-10). Ana ve vurgu rengi otelin seçimi olarak kalır.
/// <c>Deep</c>: altbilgi ve başlık bantlarının en koyu tonu; <c>Field</c>: form alanı ve ikincil kutu zemini.
/// <c>AccentOnDark</c>: temanın kendi vurgusu koyu zeminde metin olarak okunmuyorsa onun yerine kullanılan ton.
/// </summary>
public sealed record ThemeDarkPalette(string Bg, string Surface, string Text, string Muted, string Border,
    string Deep, string Field, string? AccentOnDark = null);

/// <summary>Yerleşim varyantları (R2'de basılır; R1'de yalnız saklanır ve doğrulanır).</summary>
public sealed record ThemeLayout(string Header, string Hero, string HomeRooms, string RoomList);

public sealed record ThemeDefinition(
    string Id,
    string Name,
    string Description,
    ThemePalette Light,
    ThemeDarkPalette Dark,
    string HeadingFont,
    string BodyFont,
    int ButtonRadius,
    int CardRadius,
    ThemeLayout Layout,
    string DefaultMode = ThemeCatalog.ModeLight);

/// <summary>Eski 13 renk paleti (theme_preset); yalnız eski kayıtları tanımak için (panelde artık kartı yok).</summary>
public sealed record LegacyPalette(string Id, string Name, ThemePalette Colors);

/// <summary>Renk takımı grubu (panelde başlık ve süzgeç).</summary>
public sealed record PaletteGroup(string Id, string Name);

/// <summary>
/// Renk takımı (docs/THEME_PALETTES.md §2): 7 açık renk, kendi koyu paleti ve varsayılan mod. Yerleşim temasından
/// bağımsızdır; her takım her temayla kullanılabilir. 6 temanın varsayılan takımı temanınkiyle aynı kimlik ve değerdedir.
/// </summary>
public sealed record ColorPalette(
    string Id,
    string Name,
    string Group,
    string Character,
    string Fits,
    ThemePalette Light,
    ThemeDarkPalette Dark,
    string DefaultMode = ThemeCatalog.ModeLight)
{
    public bool IsDark => DefaultMode == ThemeCatalog.ModeDark;
}

/// <summary>
/// Misafir sitesi temalarının tek kaynağı (docs/THEME_REDESIGN.md §1.1, §2). Panel kartları, panel JS'i, sunucu
/// doğrulaması, kurulum sihirbazı ve testler bu listeyi kullanır; ikinci bir elle yazılmış kopya yoktur.
/// </summary>
public static class ThemeCatalog
{
    public const string DefaultId = "heritage";
    public const string ModeLight = "light";
    public const string ModeDark = "dark";

    public const int MaxButtonRadius = 50;
    public const int MaxCardRadius = 32;

    // Ayar anahtarları
    public const string KeyThemeId = "theme_id";
    /// <summary>Seçilen renk takımı. Varsa koyu palet takımdan, yoksa (eski kayıtlar) temadan gelir.</summary>
    public const string KeyPaletteId = "theme_palette_id";
    public const string KeyPrimary = "theme_color_primary";
    public const string KeyAccent = "theme_color_accent";
    public const string KeyBg = "theme_color_bg";
    public const string KeySurface = "theme_color_surface";
    public const string KeyText = "theme_color_text";
    public const string KeyMuted = "theme_color_text_muted";
    public const string KeyBorder = "theme_color_border";
    public const string KeyFontHeading = "theme_font_heading";
    public const string KeyFontBody = "theme_font_body";
    public const string KeyButtonRadius = "theme_btn_radius";
    public const string KeyCardRadius = "theme_card_radius";
    public const string KeyMode = "theme_mode";
    public const string KeyLayoutHeader = "theme_layout_header";
    public const string KeyLayoutHero = "theme_layout_hero";
    public const string KeyLayoutHomeRooms = "theme_layout_home_rooms";
    public const string KeyLayoutRoomList = "theme_layout_room_list";
    public const string KeyHomeSections = "home_sections";
    public const string KeyHomeIntroPageId = "home_intro_page_id";
    /// <summary>Eskidi: yalnız eski kayıtları tanımak için okunur, yazılmaz.</summary>
    public const string KeyLegacyPreset = "theme_preset";

    /// <summary>İzinli başlık fontları (Google Fonts, OFL).</summary>
    public static readonly IReadOnlyList<string> HeadingFonts =
    [
        "Playfair Display", "Cormorant Garamond", "Lora", "Merriweather", "Libre Baskerville", "Montserrat", "Raleway"
    ];

    /// <summary>İzinli gövde fontları (Google Fonts, OFL).</summary>
    public static readonly IReadOnlyList<string> BodyFonts =
    [
        "Inter", "Lato", "Nunito", "Open Sans", "Source Sans 3", "DM Sans"
    ];

    /// <summary>Panelde fontun yanında gösterilen kısa tanım.</summary>
    public static readonly IReadOnlyDictionary<string, string> FontHints = new Dictionary<string, string>
    {
        ["Playfair Display"] = "Klasik Serif",
        ["Cormorant Garamond"] = "Zarif Serif",
        ["Lora"] = "Modern Serif",
        ["Merriweather"] = "Okunabilir Serif",
        ["Libre Baskerville"] = "Güçlü Serif",
        ["Montserrat"] = "Geometrik Sans",
        ["Raleway"] = "İnce Sans",
        ["Inter"] = "Modern ve Temiz",
        ["Lato"] = "Sıcak Sans",
        ["Nunito"] = "Yuvarlak ve Yumuşak",
        ["Open Sans"] = "Evrensel",
        ["Source Sans 3"] = "Okunabilir",
        ["DM Sans"] = "Minimal",
    };

    public static readonly IReadOnlyList<string> Modes = [ModeLight, ModeDark];
    public static readonly IReadOnlyList<string> HeaderVariants = ["classic", "centered", "minimal"];
    public static readonly IReadOnlyList<string> HeroVariants = ["slider", "split", "compact"];
    public static readonly IReadOnlyList<string> HomeRoomsVariants = ["rail", "grid", "list"];
    public static readonly IReadOnlyList<string> RoomListVariants = ["list", "grid"];

    /// <summary>Ana sayfa bölümleri (R3'te basılır). <c>hero</c> her zaman ilk ve açıktır.</summary>
    public static readonly IReadOnlyList<string> HomeSectionIds = ["hero", "intro", "rooms", "gallery", "location"];
    public const int MaxHomeSections = 10;

    /// <summary>Bugünkü ana sayfa: hero, odalar, galeri açık; tanıtım ve konum kapalı.</summary>
    public static readonly IReadOnlyList<HomeSection> DefaultHomeSections =
    [
        new("hero", true), new("intro", false), new("rooms", true), new("gallery", true), new("location", false)
    ];

    public static readonly IReadOnlyList<ThemeDefinition> Themes =
    [
        new("heritage", "Heritage Klasik", "Sıcak tonlar, serif başlıklar ve fotoğraf ağırlıklı butik görünüm.",
            new("#7C5C3E", "#C9A96E", "#FAF7F2", "#FFFFFF", "#2C2411", "#7A6A55", "#E8DDD0"),
            // Bugünkü koyu mod paleti; Heritage kullanan otellerde koyu görünüm birebir aynı kalır.
            new("#15100B", "#1F1710", "#F0E8DC", "#A89070", "#3A2E22", "#0D0905", "#2A2018"),
            "Playfair Display", "Inter", 4, 12, new("classic", "slider", "rail", "list")),

        new("modern", "Sade Modern", "Beyaz zemin ve net çizgiler; şehir ve iş oteli.",
            new("#22303C", "#2F6690", "#FFFFFF", "#F4F6F8", "#1A2228", "#56626B", "#DDE3E8"),
            new("#0F1418", "#182027", "#E8EDF1", "#9AA7B1", "#2A343C", "#090C0F", "#212B33", "#7FB0D8"),
            "Montserrat", "DM Sans", 6, 8, new("minimal", "split", "grid", "grid")),

        new("nature", "Doğa ve Bungalov", "Toprak ve orman tonları, yumuşak köşeler.",
            new("#2F4A36", "#985C30", "#F6F3EC", "#FFFFFF", "#1F2A22", "#56655A", "#DCD6C8"),
            new("#111612", "#1A221C", "#E7EDE6", "#9DAE9F", "#2C3A2F", "#0A0D0B", "#232D25", "#D19A6A"),
            "Lora", "Nunito", 10, 16, new("classic", "slider", "grid", "list")),

        new("resort", "Deniz ve Tatil Köyü", "Ferah deniz mavisi ve mercan, hap biçimli düğmeler.",
            new("#0F4C5C", "#E07A5F", "#F4F8F9", "#FFFFFF", "#12303A", "#4A656D", "#D3E2E6"),
            new("#0B1A1F", "#12262D", "#E3F0F2", "#93B0B7", "#21404A", "#061013", "#1A323A"),
            // Hap düğme: 50 px (doğrulama üst sınırı) düğme yüksekliğinin yarısını aştığı için tam yuvarlak uç verir.
            "Raleway", "Open Sans", 50, 20, new("centered", "slider", "rail", "grid")),

        new("noir", "Koyu Butik", "Koyu öncelikli, keskin köşeli editoryal görünüm.",
            new("#1C1C1F", "#B8925A", "#F4F1EC", "#FFFFFF", "#1C1C1F", "#5E5A55", "#E2DCD3"),
            new("#111012", "#1B1A1D", "#EDE6DA", "#A39C90", "#2E2B30", "#09080A", "#252327"),
            "Cormorant Garamond", "DM Sans", 0, 0, new("minimal", "compact", "list", "list"), ModeDark),

        new("mediterranean", "Akdeniz Taş Ev", "Kiremit ve lacivert, sakin tipografi.",
            new("#8A3B2E", "#2E5E8A", "#FBF7F0", "#FFFFFF", "#2B211C", "#66574D", "#EADFCF"),
            new("#16110F", "#211915", "#F1E7DD", "#B09D8E", "#3A2C25", "#0D0A08", "#2C221D", "#8FB4D9"),
            "Libre Baskerville", "Source Sans 3", 4, 6, new("centered", "compact", "grid", "list")),
    ];

    /// <summary>Eski 13 palet (Codex ölçüm tablosundaki değerlerle birebir). Yalnız eski kayıtları tanımak için.</summary>
    public static readonly IReadOnlyList<LegacyPalette> LegacyPalettes =
    [
        new("warm", "Warm Butik", new("#7C5C3E", "#C9A96E", "#FAF7F2", "#FFFFFF", "#2C2411", "#7A6A55", "#E8DDD0")),
        new("ocean", "Deniz Mavisi", new("#1B2A4A", "#C9A96E", "#F8F9FA", "#FFFFFF", "#2D2D2D", "#6B6B6B", "#E0E0E0")),
        new("forest", "Orman Yeşili", new("#2D4A3E", "#8FBC8F", "#F4FAF6", "#FFFFFF", "#1A2E24", "#5A7A65", "#C8DDD0")),
        new("coffee", "Kahve", new("#4A3728", "#D4956A", "#FDF8F4", "#FFFFFF", "#2A1F18", "#8A6A55", "#EAD8C8")),
        new("night", "Gece ve Altın", new("#1A1A2E", "#E0B060", "#F5F5F8", "#FFFFFF", "#1A1A2E", "#6B6B8A", "#DDDDE8")),
        new("bordo", "Bordo ve Altın", new("#6E1E2C", "#C9A96E", "#FBF6F4", "#FFFFFF", "#2A1418", "#8A6A6E", "#ECD9D5")),
        new("lavender", "Lavanta", new("#5B4B8A", "#B39DDB", "#F7F5FB", "#FFFFFF", "#241B33", "#726B8A", "#E2DCEF")),
        new("sunset", "Gün Batımı", new("#B5502F", "#E8A87C", "#FDF6F1", "#FFFFFF", "#3A1E14", "#8A6555", "#F0DDD0")),
        new("emerald", "Zümrüt", new("#0E5C4A", "#58C0A0", "#F1FAF7", "#FFFFFF", "#0C2A22", "#4E7A6E", "#C6E6DC")),
        new("charcoal", "Antrasit", new("#2B2B2E", "#A0824B", "#F6F6F7", "#FFFFFF", "#1C1C1E", "#6E6E73", "#E1E1E4")),
        new("rose", "Gül Kurusu", new("#A15C6B", "#E8B7C0", "#FCF6F7", "#FFFFFF", "#3A2028", "#8A6570", "#F0DEE2")),
        new("turquoise", "Turkuaz", new("#10707A", "#6FC7CE", "#F0FAFB", "#FFFFFF", "#0B2E31", "#4E7E82", "#C6E7EA")),
        new("sand", "Altın Çöl", new("#8A6D3B", "#D9B96A", "#FCF9F1", "#FFFFFF", "#2E2410", "#8A7A55", "#EBE0C8")),
    ];

    /// <summary>Renk takımı grupları (panel başlıkları ve süzgeç sırası).</summary>
    public static readonly IReadOnlyList<PaletteGroup> PaletteGroups =
    [
        new("acik", "Açık"), new("dogal", "Doğal"), new("canli", "Canlı"), new("koyu", "Koyu")
    ];

    /// <summary>
    /// 23 renk takımı (docs/THEME_PALETTES.md §5; kontrast ve ΔE00 kuralları ThemeCatalogTests'te). R1 temalarının
    /// varsayılan takımları değerlerini temadan alır (ikinci kopya yok); diğer 17 takımın değerleri belgedeki tablodur.
    /// </summary>
    public static readonly IReadOnlyList<ColorPalette> Palettes =
    [
        FromTheme("modern", "Arduvaz ve Çelik Mavisi", "acik",
            "Beyaz zemin, serin gri-mavi; net ve kurumsal.",
            "Şehir ve iş oteli, apart"),
        new("travertine", "Traverten ve Grafit", "acik",
            "Taş beji, koyu grafit; minimal ve sessiz.",
            "Minimal tasarım oteli, villa, apart",
            new("#3D3935", "#B9A48A", "#F3F0EA", "#FAF8F4", "#24211E", "#615A52", "#DED8CE"),
            new("#161514", "#1E1D1C", "#EBEBEA", "#A7A5A4", "#3A3937", "#0F0E0D", "#282725"), ModeLight),
        new("lilac", "Lavanta ve Gri", "acik",
            "Lavanta moru, açık gri; yumuşak ve huzurlu.",
            "Lavanta bahçeli otel, kır oteli, butik",
            new("#4C4470", "#B8AEDB", "#F6F5FA", "#FFFFFF", "#1F1C2E", "#5E5A70", "#E0DDEA"),
            new("#17141D", "#1E1C26", "#ECEAF0", "#A8A4B3", "#3A3745", "#100D16", "#28252F"), ModeLight),
        new("mono", "Fildişi ve Siyah", "acik",
            "Siyah-beyaz, galeri sadeliği; fotoğraf öne çıkar.",
            "Fotoğraf ağırlıklı butik, mimari otel",
            new("#111111", "#8C8C8C", "#FFFFFF", "#F6F5F2", "#111111", "#5C5C5C", "#E3E2DE"),
            new("#151515", "#1D1D1D", "#EBEBEB", "#A6A6A6", "#393939", "#0E0E0E", "#272727", "#8F8F8F"), ModeLight),
        new("marine", "Lacivert ve Sinyal Kırmızısı", "acik",
            "Beyaz zemin, lacivert, sinyal kırmızısı; denizci çizgisi.",
            "Marina ve yat limanı oteli, sahil kasabası",
            new("#1C2F5A", "#C8343A", "#FFFFFF", "#F3F5F9", "#141B2E", "#545C6E", "#DDE2EA"),
            new("#13151E", "#1B1D27", "#EAEBF1", "#A3A5B5", "#363846", "#0C0E17", "#252630", "#F45D5B"), ModeLight),
        new("bordeaux", "Bordo ve Krem", "acik",
            "Klasik bordo, krem; ağırbaşlı ve geleneksel.",
            "Tarihi otel, konak, şehir oteli",
            new("#6E1E2C", "#E3D0AE", "#FBF8F3", "#FFFFFF", "#2A1418", "#73595D", "#EAE0D6"),
            new("#1F1213", "#271A1B", "#F4E8E9", "#B9A0A1", "#473435", "#180A0B", "#312324"), ModeLight),
        FromTheme("heritage", "Kahve ve Altın", "dogal",
            "Sıcak kahve, yumuşak altın; bugünkü görünüm.",
            "Butik otel, taş konak, şehir pansiyonu"),
        FromTheme("nature", "Orman ve Bakır", "dogal",
            "Koyu orman yeşili, bakır vurgu.",
            "Bungalov, dağ evi, çiftlik"),
        FromTheme("mediterranean", "Kiremit ve Lacivert", "dogal",
            "Kiremit kırmızısı ve lacivert; taş ev sıcaklığı.",
            "Ege/Akdeniz taş ev, bağ evi"),
        new("sage", "Adaçayı ve Keten", "dogal",
            "Yumuşak adaçayı yeşili, keten bej; dingin.",
            "Eko otel, yoga/retreat, köy evi",
            new("#4F6B57", "#E0CFB1", "#EDF0E8", "#F8FAF5", "#1E2A22", "#526056", "#D5DACB"),
            new("#101712", "#181F1A", "#E8ECE9", "#9FA8A1", "#333B35", "#08100A", "#212823"), ModeLight),
        new("olive", "Zeytin ve Hardal", "dogal",
            "Zeytin yeşili, hardal sarısı; güneşli ve rustik.",
            "Zeytinlik/çiftlik oteli, Ege köyü",
            new("#4D5226", "#D69A1C", "#F4F1E6", "#FBF9F1", "#24261A", "#5C5E47", "#DEDACA"),
            new("#161609", "#1E1E14", "#EBEBE5", "#A6A798", "#393A2C", "#0F0F02", "#27271D"), ModeLight),
        new("terracotta", "Terrakota ve Safran", "dogal",
            "Pişmiş toprak, safran; sıcak ve güneşli zemin.",
            "Kapadokya, Bodrum taş ev, butik",
            new("#A93F1F", "#E9B44C", "#F3E2D3", "#FBF3EC", "#2E1A12", "#6B4B3E", "#E4CDBB"),
            new("#1F130E", "#261B17", "#F3E9E6", "#B8A199", "#463530", "#180B05", "#302420"), ModeLight),
        new("cocoa", "Kakao ve Kayısı", "dogal",
            "Bitter kakao, kayısı; sıcak ve iştah açıcı.",
            "Gastronomi oteli, kahvaltısıyla ünlü pansiyon",
            new("#4A2C21", "#F49A5E", "#F9E9DC", "#FFF8F2", "#2A1A14", "#6E5246", "#EBD6C6"),
            new("#1D140F", "#241C18", "#EFEAE8", "#B0A39F", "#423732", "#160C07", "#2E2521"), ModeLight),
        FromTheme("resort", "Deniz ve Mercan", "canli",
            "Derin deniz mavisi ve mercan; ferah, yazlık.",
            "Tatil köyü, sahil oteli"),
        new("powder", "Pudra ve Yeşil", "canli",
            "Pudra pembe zemin, koyu yeşil; taze ve zarif.",
            "Butik pansiyon, kafe-otel, düğün mekânı",
            new("#1F4A3C", "#E8A89C", "#F8E6E1", "#FFF8F6", "#1E2B26", "#5C5450", "#EBD3CB"),
            new("#0C1814", "#15201C", "#E7ECEA", "#9CA9A3", "#2F3C37", "#04110C", "#1E2925"), ModeLight),
        new("plum", "Mürdüm ve Fıstık", "canli",
            "Koyu mürdüm, fıstık yeşili; cesur ve modern.",
            "Tasarım butiği, sanat oteli",
            new("#4A2040", "#A9C27A", "#F7F2F5", "#FFFFFF", "#24141F", "#6A5463", "#E5D9E0"),
            new("#1C1319", "#241B22", "#F0E9EE", "#B1A2AC", "#43353F", "#150B12", "#2E242B"), ModeLight),
        new("cobalt", "Kobalt ve Limon", "canli",
            "Kobalt mavisi, limon sarısı, tereyağı zemin; neşeli.",
            "Aile oteli, sahil pansiyonu, yaz kampı",
            new("#24439A", "#F2CF55", "#FBF7E6", "#FFFFFF", "#161E3A", "#545A70", "#E8E1C4"),
            new("#15151E", "#1D1D26", "#EBEAF2", "#A5A4B6", "#383845", "#0E0D16", "#262630"), ModeLight),
        new("aegean", "Ege Mavisi ve Begonvil", "canli",
            "Ege mavisi, begonvil pembesi; adalar.",
            "Ada oteli, Cycladic/beyaz badanalı butik",
            new("#1F5F8B", "#BE3D76", "#F1F6F9", "#FFFFFF", "#14283A", "#4F6475", "#D4E1EA"),
            new("#0E161F", "#161E27", "#E6EBF2", "#9BA7B6", "#2F3A46", "#060F17", "#1F2830", "#E56297"), ModeLight),
        FromTheme("noir", "Siyah ve Pirinç", "koyu",
            "Kömür siyahı, pirinç; editoryal ve gece.",
            "Tasarım oteli, şehir butiği, bar-restoranlı otel"),
        new("midnight", "Gece Mavisi ve Şampanya", "koyu",
            "Lacivert gece, şampanya ışığı; sakin lüks.",
            "Şehir lüks oteli, marina, rooftop",
            new("#1A2F5E", "#DCC9A6", "#F5F3EF", "#FFFFFF", "#161E30", "#586075", "#DCD8D0"),
            new("#0A1630", "#101F3D", "#E9ECF4", "#9DAAC4", "#243456", "#050C1C", "#172849"), ModeDark),
        new("petrol", "Petrol ve Nane", "koyu",
            "Derin petrol yeşili, serin nane; spa havası.",
            "Termal/spa otel, wellness, göl kenarı",
            new("#174B4B", "#9ED2C0", "#EFF5F3", "#FAFDFC", "#102826", "#4C6663", "#CFE0DC"),
            new("#0A1E1F", "#10292A", "#E4F1EE", "#93B5AF", "#1F3D3E", "#051213", "#163435"), ModeDark),
        new("wine", "Şarap ve Gül", "koyu",
            "Bordo/şarap, gül kurusu; romantik ve kadifemsi.",
            "Bağ oteli, romantik butik, konak",
            new("#6A1F33", "#E4B4A8", "#FAF3F2", "#FFFFFF", "#2A1218", "#77575E", "#EDDCDD"),
            new("#1A0E12", "#251419", "#F3E6E8", "#BC9AA1", "#3D2229", "#10080B", "#2E1A20"), ModeDark),
        new("graphite", "Grafit ve Turuncu", "koyu",
            "Grafit gri, enerjik turuncu; endüstriyel-şehirli.",
            "Loft otel, hostel, şehir merkezi",
            new("#2A2D32", "#E8692C", "#F5F5F3", "#FFFFFF", "#1D1F22", "#5D6167", "#DFE0DD"),
            new("#131417", "#1B1D21", "#ECEDEE", "#A2A6AC", "#2E3136", "#0B0C0E", "#24272C", "#F08A55"), ModeDark),
    ];

    private static ColorPalette FromTheme(string id, string name, string group, string character, string fits)
    {
        var theme = Themes.First(t => t.Id == id);
        return new ColorPalette(id, name, group, character, fits, theme.Light, theme.Dark, theme.DefaultMode);
    }

    public static ThemeDefinition Default => Themes[0];

    public static ThemeDefinition? Find(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Themes.FirstOrDefault(t => t.Id == id.Trim());

    /// <summary>Beyaz liste: yalnız katalogdaki takım kimlikleri (büyük-küçük harf duyarlı).</summary>
    public static ColorPalette? FindPalette(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Palettes.FirstOrDefault(p => p.Id == id.Trim());

    /// <summary>Temanın varsayılan renk takımı (kimliği temanınkiyle aynı).</summary>
    public static ColorPalette DefaultPaletteOf(ThemeDefinition theme) => FindPalette(theme.Id)!;

    public static LegacyPalette? FindLegacy(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : LegacyPalettes.FirstOrDefault(p => p.Id == id.Trim());

    /// <summary>Renkleri bu paletle birebir aynı olan eski palet (panelde seçili kart); yoksa null.</summary>
    public static LegacyPalette? MatchLegacy(ThemePalette colors) =>
        LegacyPalettes.FirstOrDefault(p => p.Colors == colors);
}

public sealed record HomeSection(string Id, bool On);
