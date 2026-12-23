extern alias WebHost;

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Helpers;
using ThemeMarkup = WebHost::IVA.HotelManagement.Web.Services.ThemeMarkup;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 06.11.2026: Tema yeniden tasarımı R1 (docs/THEME_REDESIGN.md §6, §11 test 1–4).
// Katalog, WCAG kontrast hesabı, eski kayıtların çözümlenmesi, beyaz liste ve tek tema başlığı.
// JS kontrast modülünün davranış testi bu xUnit projesinin dışında, ayrıca Node ile çalıştırılır
// (yayın kapısı atlanan testi kabul etmediği için burada Node'a bağlı test yoktur):
//     node --test IVA.HotelManagement.Tests/js/theme-contrast.test.js
public sealed class ThemeCatalogTests
{
    private static string Repo => IsolatedSaasHost.FindRepository();
    private static string Web => Path.Combine(Repo, "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    // ---------------------------------------------------------------- test 1: katalog

    [Fact]
    public void CatalogHasSixThemesWithUniqueIdsAllowedFontsAndVariants()
    {
        Assert.Equal(6, ThemeCatalog.Themes.Count);
        Assert.Equal(ThemeCatalog.Themes.Count, ThemeCatalog.Themes.Select(t => t.Id).Distinct().Count());
        Assert.Equal(ThemeCatalog.DefaultId, ThemeCatalog.Default.Id);
        foreach (var t in ThemeCatalog.Themes)
        {
            Assert.Contains(t.HeadingFont, ThemeCatalog.HeadingFonts);
            Assert.Contains(t.BodyFont, ThemeCatalog.BodyFonts);
            Assert.Contains(t.DefaultMode, ThemeCatalog.Modes);
            Assert.Contains(t.Layout.Header, ThemeCatalog.HeaderVariants);
            Assert.Contains(t.Layout.Hero, ThemeCatalog.HeroVariants);
            Assert.Contains(t.Layout.HomeRooms, ThemeCatalog.HomeRoomsVariants);
            Assert.Contains(t.Layout.RoomList, ThemeCatalog.RoomListVariants);
            Assert.InRange(t.ButtonRadius, 0, ThemeCatalog.MaxButtonRadius);
            Assert.InRange(t.CardRadius, 0, ThemeCatalog.MaxCardRadius);
            foreach (var c in Colors(t.Light).Concat([t.Dark.Bg, t.Dark.Surface, t.Dark.Text, t.Dark.Muted, t.Dark.Border, t.Dark.Deep, t.Dark.Field]))
                Assert.True(ThemeContrast.IsHex(c) && c == c.ToUpperInvariant(), $"{t.Id}: {c}");
            Assert.False(string.IsNullOrWhiteSpace(t.Name));
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
        }
        foreach (var font in ThemeCatalog.HeadingFonts.Concat(ThemeCatalog.BodyFonts))
            Assert.True(ThemeCatalog.FontHints.ContainsKey(font), font);
        // Bugünkü site Heritage'dur: varsayılan tema eski düzenin değerleriyle birebir.
        var heritage = ThemeCatalog.Default;
        Assert.Equal(new ThemePalette("#7C5C3E", "#C9A96E", "#FAF7F2", "#FFFFFF", "#2C2411", "#7A6A55", "#E8DDD0"), heritage.Light);
        Assert.Equal(("Playfair Display", "Inter", 4, 12), (heritage.HeadingFont, heritage.BodyFont, heritage.ButtonRadius, heritage.CardRadius));
        Assert.Equal(new ThemeLayout("classic", "slider", "rail", "list"), heritage.Layout);
        Assert.Equal(("#15100B", "#1F1710", "#F0E8DC", "#A89070", "#3A2E22", "#0D0905", "#2A2018"),
            (heritage.Dark.Bg, heritage.Dark.Surface, heritage.Dark.Text, heritage.Dark.Muted, heritage.Dark.Border, heritage.Dark.Deep, heritage.Dark.Field));
    }

    [Fact]
    public void EveryThemeIsReadableInLightAndDark()
    {
        foreach (var t in ThemeCatalog.Themes)
        {
            var l = t.Light;
            var d = t.Dark;
            var pairs = new (string Name, string Fg, string Bg)[]
            {
                ("metin/zemin", l.Text, l.Bg), ("soluk/zemin", l.Muted, l.Bg), ("soluk/yüzey", l.Muted, l.Surface),
                ("ana düğme yazısı", ThemeContrast.InkFor(l.Primary), l.Primary),
                ("vurgu düğme yazısı", ThemeContrast.InkFor(l.Accent), l.Accent),
                ("koyu metin/zemin", d.Text, d.Bg), ("koyu soluk/zemin", d.Muted, d.Bg), ("koyu soluk/yüzey", d.Muted, d.Surface),
                ("koyu vurgu metni", ThemeSettings.AccentTextOnDark(t, l.Accent), d.Bg),
            };
            foreach (var (name, fg, bg) in pairs)
                Assert.True(ThemeContrast.Ratio(fg, bg) >= ThemeContrast.Minimum, $"{t.Id} {name}: {ThemeContrast.Ratio(fg, bg):0.00}");
            Assert.Empty(ThemeSettings.ContrastWarnings(t, l));
        }
    }

    [Fact]
    public void LegacyPalettesAreTheThirteenOldPresetsAndMatchExactly()
    {
        Assert.Equal(
            ["warm", "ocean", "forest", "coffee", "night", "bordo", "lavender", "sunset", "emerald", "charcoal", "rose", "turquoise", "sand"],
            ThemeCatalog.LegacyPalettes.Select(p => p.Id));
        foreach (var p in ThemeCatalog.LegacyPalettes)
        {
            Assert.Same(p, ThemeCatalog.FindLegacy(p.Id));
            Assert.Same(p, ThemeCatalog.MatchLegacy(p.Colors with { }));
        }
        Assert.Null(ThemeCatalog.MatchLegacy(ThemeCatalog.LegacyPalettes[0].Colors with { Primary = "#7C5C3F" }));
        Assert.Null(ThemeCatalog.Find("HERITAGE-x"));
        Assert.Null(ThemeCatalog.Find(null));
    }

    // ---------------------------------------------------------------- test 2: kontrast

    // Codex ölçüm tablosu (THEME_REDESIGN §3): beyaz/vurgu, soluk/zemin, soluk/yüzey, metin/zemin.
    public static TheoryData<string, double, double, double, double> CodexTable => new()
    {
        { "warm", 2.24, 4.89, 5.22, 14.37 }, { "ocean", 2.24, 5.06, 5.33, 13.07 }, { "forest", 2.15, 4.51, 4.77, 13.60 },
        { "coffee", 2.53, 4.66, 4.91, 15.23 }, { "night", 1.99, 4.71, 5.13, 15.68 }, { "bordo", 2.24, 4.49, 4.81, 16.17 },
        { "lavender", 2.40, 4.64, 5.02, 15.17 }, { "sunset", 2.03, 4.82, 5.16, 14.27 }, { "emerald", 2.22, 4.56, 4.85, 14.42 },
        { "charcoal", 3.63, 4.70, 5.07, 15.75 }, { "rose", 1.76, 4.71, 5.03, 13.88 }, { "turquoise", 1.96, 4.27, 4.54, 13.64 },
        { "sand", 1.89, 4.00, 4.20, 14.51 },
    };

    [Theory]
    [MemberData(nameof(CodexTable))]
    public void RatioMatchesTheCodexMeasurementTable(string id, double whiteAccent, double mutedBg, double mutedSurface, double textBg)
    {
        var c = ThemeCatalog.FindLegacy(id)!.Colors;
        Assert.Equal(whiteAccent, Round(ThemeContrast.Ratio(ThemeContrast.White, c.Accent)));
        Assert.Equal(mutedBg, Round(ThemeContrast.Ratio(c.Muted, c.Bg)));
        Assert.Equal(mutedSurface, Round(ThemeContrast.Ratio(c.Muted, c.Surface)));
        Assert.Equal(textBg, Round(ThemeContrast.Ratio(c.Text, c.Bg)));
        // Otomatik düğme yazısı bütün eski vurgu ve ana renklerde eşiği geçer (beyaz yazı 13 paletin 13'ünde geçmiyordu).
        Assert.True(ThemeContrast.Ratio(ThemeContrast.InkFor(c.Accent), c.Accent) >= ThemeContrast.Minimum);
        Assert.True(ThemeContrast.Ratio(ThemeContrast.InkFor(c.Primary), c.Primary) >= ThemeContrast.Minimum);
        Assert.Equal(ThemeContrast.Ink, ThemeContrast.InkFor(c.Accent));
    }

    private static double Round(double v) => Math.Round(v + 1e-9, 2, MidpointRounding.AwayFromZero);

    [Fact]
    public void ContrastBasicsNormalizeAndSuggest()
    {
        Assert.Equal(21.0, Math.Round(ThemeContrast.Ratio("#000000", "#FFFFFF"), 4));
        Assert.Equal(1.0, ThemeContrast.Ratio("#7C5C3E", "#7c5c3e"));
        Assert.Equal(ThemeContrast.Ratio("#123456", "#FEDCBA"), ThemeContrast.Ratio("#FEDCBA", "#123456"));
        Assert.Equal("#AABBCC", ThemeContrast.Normalize(" #abc "));
        Assert.Equal("#7C5C3E", ThemeContrast.Normalize("#7c5c3e"));
        foreach (var bad in new[] { null, "", "red", "#12345", "#1234567", "7C5C3E", "#GGGGGG", "#7C5C3E;}" })
            Assert.Null(ThemeContrast.Normalize(bad));
        Assert.False(ThemeContrast.IsHex("#abc"));
        Assert.True(ThemeContrast.IsHex("#ABCdef"));
        Assert.Equal(ThemeContrast.White, ThemeContrast.InkFor("#000000"));
        Assert.Equal(ThemeContrast.Ink, ThemeContrast.InkFor("#FFFFFF"));

        // Öneri: eşiği geçen ilk ton; zaten geçiyorsa renk aynen döner.
        foreach (var p in ThemeCatalog.LegacyPalettes)
        {
            var s = ThemeContrast.Suggest(p.Colors.Muted, p.Colors.Bg);
            Assert.True(ThemeContrast.Ratio(s, p.Colors.Bg) >= ThemeContrast.Minimum, p.Id);
            Assert.True(ThemeContrast.IsHex(s));
        }
        Assert.Equal("#2C2411", ThemeContrast.Suggest("#2C2411", "#FAF7F2"));
        var light = ThemeContrast.Suggest("#5A4A3A", "#15100B");
        Assert.True(ThemeContrast.Ratio(light, "#15100B") >= ThemeContrast.Minimum);
        Assert.True(ThemeContrast.Luminance(light) > ThemeContrast.Luminance("#5A4A3A"));
    }

    [Fact]
    public void LowContrastPaletteGetsWarningsWithPassingSuggestionsButNeverBlocks()
    {
        var sand = ThemeCatalog.FindLegacy("sand")!.Colors;
        var warnings = ThemeSettings.ContrastWarnings(ThemeCatalog.Default, sand);
        Assert.Equal([ThemeCatalog.KeyMuted, ThemeCatalog.KeyMuted], warnings.Select(w => w.Key));
        var suggested = warnings[0].Suggested;
        Assert.True(ThemeContrast.Ratio(suggested, sand.Bg) >= ThemeContrast.Minimum);
        Assert.True(ThemeContrast.Ratio(suggested, sand.Surface) >= ThemeContrast.Minimum);
        Assert.Contains("4,00:1 (en az 4,5)", warnings[0].Message);
        Assert.Contains(suggested, warnings[0].Message);
        Assert.Empty(ThemeSettings.ContrastWarnings(ThemeCatalog.Default, ThemeCatalog.FindLegacy("warm")!.Colors));

        // Heritage koyu zemininde okunmayan vurgu: koyu mod uyarısı (vurgu metni temanın kendi vurgusu değilse aynen kullanılır).
        var dim = ThemeCatalog.Default.Light with { Accent = "#3A2A1A" };
        var dark = Assert.Single(ThemeSettings.ContrastWarnings(ThemeCatalog.Default, dim));
        Assert.Equal(ThemeCatalog.KeyAccent, dark.Key);
        Assert.True(ThemeContrast.Ratio(dark.Suggested, ThemeCatalog.Default.Dark.Bg) >= ThemeContrast.Minimum);

        // Ortak örnek tablosu: hiçbir eski palet kaydı engellenmez (uyarılar yalnız bilgi).
        foreach (var p in ThemeCatalog.LegacyPalettes)
            Assert.True(ThemeSettings.Validate(InputOf(p.Colors)).IsValid, p.Id);
    }

    [Fact]
    public void SharedSampleTableMatchesCSharpAndJsUsesTheSameFormula()
    {
        var path = Path.Combine(Repo, "IVA.HotelManagement.Tests", "js", "theme-contrast-samples.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var count = 0;
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            var fg = s.GetProperty("fg").GetString()!;
            var bg = s.GetProperty("bg").GetString()!;
            Assert.Equal(s.GetProperty("ratio").GetDouble(), Math.Round(ThemeContrast.Ratio(fg, bg), 4), 4);
            Assert.Equal(s.GetProperty("inkOnBg").GetString(), ThemeContrast.InkFor(bg));
            count++;
        }
        Assert.True(count >= 60, $"örnek sayısı {count}");

        var js = Read("wwwroot", "js", "theme-contrast.js");
        foreach (var constant in new[] { "0.04045", "12.92", "0.055", "1.055", "2.4", "0.2126", "0.7152", "0.0722", "0.05", "4.5", "'#FFFFFF'", "'#141414'" })
            Assert.Contains(constant, js);
        Assert.Contains("root.IvaThemeContrast = api", js);
        Assert.Contains("module.exports", js);
    }

    // ---------------------------------------------------------------- test 4: çözümleyici

    private static Dictionary<string, string?> SettingsOf(ThemePalette c, string? preset = null) => new()
    {
        [ThemeCatalog.KeyPrimary] = c.Primary, [ThemeCatalog.KeyAccent] = c.Accent, [ThemeCatalog.KeyBg] = c.Bg,
        [ThemeCatalog.KeySurface] = c.Surface, [ThemeCatalog.KeyText] = c.Text, [ThemeCatalog.KeyMuted] = c.Muted,
        [ThemeCatalog.KeyBorder] = c.Border, [ThemeCatalog.KeyLegacyPreset] = preset,
        [ThemeCatalog.KeyFontHeading] = "Playfair Display", [ThemeCatalog.KeyFontBody] = "Inter",
        [ThemeCatalog.KeyButtonRadius] = "4px", [ThemeCatalog.KeyCardRadius] = "12px", [ThemeCatalog.KeyMode] = "light",
    };

    public static TheoryData<string> LegacyIds()
    {
        var data = new TheoryData<string>();
        foreach (var p in ThemeCatalog.LegacyPalettes) data.Add(p.Id);
        data.Add("custom");
        return data;
    }

    [Theory]
    [MemberData(nameof(LegacyIds))]
    public void OldRecordsResolveToHeritageWithTheirOwnColorsAndTheSameRootValues(string presetId)
    {
        var colors = ThemeCatalog.FindLegacy(presetId)?.Colors
                     ?? new ThemePalette("#123456", "#ABCDEF", "#FDFDFD", "#FFFFFF", "#111111", "#555555", "#DDDDDD");
        var theme = ThemeSettings.Resolve(SettingsOf(colors, presetId));

        Assert.Equal(ThemeCatalog.DefaultId, theme.Id);
        Assert.Equal(colors, theme.Light);
        Assert.Equal(presetId, theme.LegacyPreset);
        Assert.Empty(theme.InvalidKeys);
        Assert.Equal(ThemeCatalog.Default.Layout, theme.Layout);
        Assert.Equal(ThemeCatalog.DefaultHomeSections, theme.HomeSections);

        // Eski _Layout'un bastığı --iva-* değerleri (aynı ad, aynı değer).
        var css = ThemeMarkup.Variables(theme).ToString()!;
        var root = css[..css.IndexOf(":root[data-mode", StringComparison.Ordinal)];
        foreach (var (name, value) in OldRootValues(colors, "Playfair Display", "Inter", "4px", "12px"))
            Assert.Contains($"    {name}: {value};\n", root);
        Assert.Single(Regex.Matches(css, @"^:root \{", RegexOptions.Multiline));
        Assert.Single(Regex.Matches(css, @"^:root\[data-mode=""dark""\] \{", RegexOptions.Multiline));
    }

    private static IEnumerable<(string, string)> OldRootValues(ThemePalette c, string heading, string body, string btn, string card) =>
    [
        ("--iva-primary", c.Primary), ("--iva-accent", c.Accent), ("--iva-bg", c.Bg), ("--iva-surface", c.Surface),
        ("--iva-text", c.Text), ("--iva-text-muted", c.Muted), ("--iva-border", c.Border),
        ("--iva-font-heading", $"'{heading}', Georgia, serif"), ("--iva-font-body", $"'{body}', system-ui, sans-serif"),
        ("--iva-btn-radius", btn), ("--iva-card-radius", card),
    ];

    [Fact]
    public void CevizLikeHotelKeepsItsValuesAndGetsDarkInkOnTheAccent()
    {
        var coffee = ThemeCatalog.FindLegacy("coffee")!.Colors;
        var settings = SettingsOf(coffee, "coffee");
        settings[ThemeCatalog.KeyFontHeading] = "Raleway";
        settings[ThemeCatalog.KeyFontBody] = "Nunito";
        settings[ThemeCatalog.KeyButtonRadius] = "9px";
        settings[ThemeCatalog.KeyCardRadius] = "12px";
        var theme = ThemeSettings.Resolve(settings);

        Assert.Empty(theme.InvalidKeys);
        Assert.Equal(("Raleway", "Nunito", 9, 12, "light"), (theme.HeadingFont, theme.BodyFont, theme.ButtonRadius, theme.CardRadius, theme.Mode));
        Assert.Equal(ThemeContrast.Ink, theme.AccentInk);
        Assert.Equal(ThemeContrast.White, theme.PrimaryInk);
        var css = ThemeMarkup.Variables(theme).ToString()!;
        foreach (var (name, value) in OldRootValues(coffee, "Raleway", "Nunito", "9px", "12px"))
            Assert.Contains($"    {name}: {value};\n", css);
        Assert.Contains("    --iva-accent-ink: #141414;\n", css);
        Assert.Contains("    --iva-primary-ink: #FFFFFF;\n", css);
        Assert.Contains("    --iva-accent-text: #D4956A;\n", css);
        Assert.Contains("family=Raleway:wght@300;400;500;600;700", theme.GoogleFontsUrl);
        Assert.Contains("family=Nunito:wght@300;400;500;600;700", theme.GoogleFontsUrl);
        Assert.Contains("display=swap", theme.GoogleFontsUrl);
        Assert.Equal("data-mode=\"light\" data-theme=\"heritage\" data-header=\"classic\" data-hero=\"slider\"",
            ThemeMarkup.HtmlAttributes(theme).ToString());
        Assert.StartsWith("data-mode=\"dark\"", ThemeMarkup.HtmlAttributes(theme, forceDark: true).ToString());
    }

    [Fact]
    public void MissingKeysFallBackToTheOldLayoutDefaultsAndDarkBlockIsTheOldHeritageDarkPalette()
    {
        var theme = ThemeSettings.Resolve(new Dictionary<string, string?>());
        Assert.Empty(theme.InvalidKeys);
        Assert.Null(theme.LegacyPreset);
        var css = ThemeMarkup.Variables(theme).ToString()!;
        foreach (var (name, value) in OldRootValues(ThemeCatalog.Default.Light, "Playfair Display", "Inter", "4px", "12px"))
            Assert.Contains($"    {name}: {value};\n", css);
        var dark = css[css.IndexOf(":root[data-mode=\"dark\"]", StringComparison.Ordinal)..];
        foreach (var line in new[] { "color-scheme: dark", "--iva-bg: #15100B", "--iva-surface: #1F1710", "--iva-text: #F0E8DC",
                     "--iva-text-muted: #A89070", "--iva-border: #3A2E22", "--iva-dark-deep: #0D0905", "--iva-dark-field: #2A2018",
                     "--iva-accent-text: #C9A96E" })
            Assert.Contains("    " + line + ";\n", dark);
    }

    [Fact]
    public void BrokenAndOddValuesAreReadSafely()
    {
        var theme = ThemeSettings.Resolve(new Dictionary<string, string?>
        {
            [ThemeCatalog.KeyThemeId] = "nope", [ThemeCatalog.KeyPrimary] = "red", [ThemeCatalog.KeyAccent] = "#c9a96e",
            [ThemeCatalog.KeyBg] = "#fff", [ThemeCatalog.KeyText] = "#2C2411;}</style><script>",
            [ThemeCatalog.KeyFontHeading] = "Comic Sans", [ThemeCatalog.KeyFontBody] = "inter",
            [ThemeCatalog.KeyButtonRadius] = "abc", [ThemeCatalog.KeyCardRadius] = "99px", [ThemeCatalog.KeyMode] = "sepia",
            [ThemeCatalog.KeyLayoutHeader] = "huge", [ThemeCatalog.KeyHomeSections] = "{not json",
            [ThemeCatalog.KeyHomeIntroPageId] = "-3", [ThemeCatalog.KeyLegacyPreset] = "unknown",
        });
        Assert.Equal(ThemeCatalog.DefaultId, theme.Id);
        Assert.Equal("#7C5C3E", theme.Light.Primary);
        Assert.Equal("#C9A96E", theme.Light.Accent);
        Assert.Equal("#FFFFFF", theme.Light.Bg);
        Assert.Equal("#2C2411", theme.Light.Text);
        Assert.Equal(("Playfair Display", "Inter", 4, 12, "light"), (theme.HeadingFont, theme.BodyFont, theme.ButtonRadius, theme.CardRadius, theme.Mode));
        Assert.Equal("classic", theme.Layout.Header);
        Assert.Equal(ThemeCatalog.DefaultHomeSections, theme.HomeSections);
        Assert.Null(theme.HomeIntroPageId);
        Assert.Null(theme.LegacyPreset);
        Assert.Equal(
            new[] { ThemeCatalog.KeyThemeId, ThemeCatalog.KeyPrimary, ThemeCatalog.KeyText, ThemeCatalog.KeyLayoutHeader, ThemeCatalog.KeyHomeSections,
                    ThemeCatalog.KeyHomeIntroPageId, ThemeCatalog.KeyFontHeading, ThemeCatalog.KeyButtonRadius, ThemeCatalog.KeyCardRadius, ThemeCatalog.KeyMode }
                .Order(), theme.InvalidKeys.Order());
        var css = ThemeMarkup.Variables(theme).ToString()!;
        Assert.DoesNotContain("<", css);
        Assert.DoesNotContain("red", css);
    }

    [Fact]
    public void ChosenThemeSuppliesItsOwnDefaultsAndDarkModeComesFromTheTheme()
    {
        foreach (var t in ThemeCatalog.Themes)
        {
            var values = ThemeSettings.ValuesOf(t);
            var theme = ThemeSettings.Resolve(values.ToDictionary(kv => kv.Key, kv => (string?)kv.Value));
            Assert.Empty(theme.InvalidKeys);
            Assert.Equal((t.Id, t.Light, t.Dark, t.Layout, t.DefaultMode), (theme.Id, theme.Light, theme.Dark, theme.Layout, theme.Mode));
            Assert.Same(ThemeCatalog.DefaultPaletteOf(t), theme.Palette);
            Assert.Equal((t.HeadingFont, t.BodyFont, t.ButtonRadius, t.CardRadius), (theme.HeadingFont, theme.BodyFont, theme.ButtonRadius, theme.CardRadius));
            var dark = ThemeMarkup.Variables(theme).ToString()!.Split(":root[data-mode=\"dark\"]")[1];
            Assert.Contains($"--iva-bg: {t.Dark.Bg};", dark);
            Assert.Contains($"--iva-accent-text: {t.Dark.AccentOnDark ?? t.Light.Accent};", dark);

            // Yalnız theme_id yazılmış kayıt: bütün değerler temadan.
            var bare = ThemeSettings.Resolve(new Dictionary<string, string?> { [ThemeCatalog.KeyThemeId] = t.Id });
            Assert.Equal((t.Light, t.HeadingFont, t.BodyFont, t.ButtonRadius, t.CardRadius), (bare.Light, bare.HeadingFont, bare.BodyFont, bare.ButtonRadius, bare.CardRadius));
        }
        // Otelin kendi vurgusu koyu zeminde aynen kullanılır (temanın açık zemin vurgusu değilse).
        Assert.Equal("#ABCDEF", ThemeSettings.AccentTextOnDark(ThemeCatalog.Find("modern")!, "#ABCDEF"));
        Assert.Equal("#7FB0D8", ThemeSettings.AccentTextOnDark(ThemeCatalog.Find("modern")!, "#2F6690"));
    }

    // ---------------------------------------------------------------- test 3 (birim): beyaz liste

    private static ThemeInput InputOf(ThemePalette c) => new(
        null, c.Primary, c.Accent, c.Bg, c.Surface, c.Text, c.Muted, c.Border, "Playfair Display", "Inter", "4", "12px", "light");

    [Fact]
    public void ValidInputIsNormalizedAndCarriesEveryKey()
    {
        var input = InputOf(ThemeCatalog.Default.Light with { Primary = "#7c5c3e" }) with
        {
            ThemeId = "resort", LayoutHeader = "centered", LayoutHero = "split", LayoutHomeRooms = "grid", LayoutRoomList = "grid",
            HomeSections = "[{\"id\":\"rooms\",\"on\":true},{\"id\":\"hero\",\"on\":false},{\"id\":\"intro\",\"on\":true}]",
        };
        var result = ThemeSettings.Validate(input);
        Assert.True(result.IsValid, string.Join(" ", result.Errors));
        Assert.Equal("#7C5C3E", result.Values[ThemeCatalog.KeyPrimary]);
        Assert.Equal("4px", result.Values[ThemeCatalog.KeyButtonRadius]);
        Assert.Equal("12px", result.Values[ThemeCatalog.KeyCardRadius]);
        Assert.Equal("resort", result.Values[ThemeCatalog.KeyThemeId]);
        Assert.Equal("split", result.Values[ThemeCatalog.KeyLayoutHero]);
        // Hero her zaman ilk ve açık; eksik bölümler varsayılan yerlerinde kapalı.
        Assert.Equal(
            "[{\"id\":\"hero\",\"on\":true},{\"id\":\"rooms\",\"on\":true},{\"id\":\"intro\",\"on\":true},{\"id\":\"gallery\",\"on\":false},{\"id\":\"location\",\"on\":false}]",
            result.Values[ThemeCatalog.KeyHomeSections]);
        Assert.Equal(18, result.Values.Count);

        var minimal = ThemeSettings.Validate(InputOf(ThemeCatalog.Default.Light));
        Assert.True(minimal.IsValid);
        Assert.Equal(12, minimal.Values.Count);
        Assert.False(minimal.Values.ContainsKey(ThemeCatalog.KeyThemeId));
    }

    public static TheoryData<string, string?> InvalidFields => new()
    {
        { "primary", "red" }, { "primary", "#abc" }, { "accent", "#12345G" }, { "bg", null }, { "text", "#2C2411;}" },
        { "fontHeading", "Comic Sans" }, { "fontHeading", "playfair display" }, { "fontBody", "" },
        { "btn", "51" }, { "btn", "-1" }, { "btn", "4em" }, { "card", "33px" }, { "card", "1e1" },
        { "mode", "auto" }, { "mode", null }, { "theme", "heritage2" }, { "header", "giant" }, { "hero", "video" },
        { "rooms", "carousel" }, { "list", "masonry" },
        { "sections", "{}" }, { "sections", "[{\"id\":\"video\",\"on\":true}]" }, { "sections", "[{\"id\":\"rooms\"},{\"id\":\"rooms\"}]" },
        { "sections", "[1,2]" }, { "sections", "not json" },
        { "sections", "[" + string.Join(",", Enumerable.Repeat("{\"id\":\"hero\",\"on\":true}", 11)) + "]" },
    };

    [Theory]
    [MemberData(nameof(InvalidFields))]
    public void InvalidFieldIsRejectedAndNothingIsReturnedForWriting(string field, string? value)
    {
        var input = InputOf(ThemeCatalog.Default.Light);
        input = field switch
        {
            "primary" => input with { Primary = value }, "accent" => input with { Accent = value }, "bg" => input with { Bg = value },
            "text" => input with { Text = value }, "fontHeading" => input with { FontHeading = value }, "fontBody" => input with { FontBody = value },
            "btn" => input with { ButtonRadius = value }, "card" => input with { CardRadius = value }, "mode" => input with { Mode = value },
            "theme" => input with { ThemeId = value }, "header" => input with { LayoutHeader = value }, "hero" => input with { LayoutHero = value },
            "rooms" => input with { LayoutHomeRooms = value }, "list" => input with { LayoutRoomList = value },
            "sections" => input with { HomeSections = value },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var result = ThemeSettings.Validate(input);
        Assert.False(result.IsValid);
        Assert.Empty(result.Values);
    }

    // ---------------------------------------------------------------- kaynak denetimleri

    [Fact]
    public void EveryGuestShellUsesTheSingleThemeHead()
    {
        foreach (var view in new[] { "Shared/_Layout.cshtml", "Shared/_BookingLayout.cshtml", "Shared/Error.cshtml", "ComingSoon/Index.cshtml" })
        {
            var src = Read("Views", view);
            Assert.Contains("_ThemeHead", src);
            Assert.Contains("ThemeMarkup.HtmlAttributes(", src);
            Assert.Contains("ThemeResolver", src);
            Assert.DoesNotContain("theme_color_primary", src);
            Assert.DoesNotContain("--iva-primary:", src);
            Assert.DoesNotContain("fonts.googleapis.com/css2?family=", src);
        }
        var head = Read("Views", "Shared", "_ThemeHead.cshtml");
        Assert.Contains("ThemeMarkup.Variables(Model)", head);
        Assert.Contains("id=\"iva-theme\"", head);
        Assert.Contains("forceDark: true", Read("Views", "ComingSoon", "Index.cshtml"));
    }

    [Fact]
    public void DarkStylesheetTakesItsPaletteFromTheThemeAndGuestButtonsUseAutomaticInk()
    {
        var dark = Read("wwwroot", "css", "theme-dark.css");
        foreach (var fixedColor in new[] { "#15100B", "#1F1710", "#F0E8DC", "#A89070", "#3A2E22", "#0D0905", "#2A2018", "rgba(201", "rgba(21,16,11", "rgba(240,232,220" })
            Assert.DoesNotContain(fixedColor, dark, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"--iva-(bg|surface|text|text-muted|border)\s*:", dark);
        Assert.Contains("color-scheme: dark", dark);

        var site = Read("wwwroot", "css", "site.css");
        Assert.Contains("var(--iva-accent-ink)", site);
        Assert.Contains("var(--iva-primary-ink)", site);
        Assert.DoesNotMatch(@"(?<![-\w])color:\s*var\(--iva-accent\)", site);
        var wizard = Read("wwwroot", "css", "pages", "reservation-wizard.css");
        Assert.Contains("var(--iva-primary-ink)", wizard);
        var cookie = Read("wwwroot", "css", "cookie-consent.css");
        Assert.Contains("var(--iva-accent-ink", cookie);
        Assert.Contains("var(--iva-surface", cookie);
    }

    [Fact]
    public void NewThemeCssUsesOnlyLogicalProperties()
    {
        var physical = new Regex(@"(?<![-\w])(margin|padding|border)-(left|right)\b|(?<![-\w])(left|right)\s*:|text-align:\s*(left|right)|(?<![-\w])(width|height)\s*:",
            RegexOptions.IgnoreCase);
        var step7 = Read("Views", "Setup", "Step7.cshtml");
        var style = Regex.Match(step7, "<style>(.*?)</style>", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(style);
        Assert.DoesNotMatch(physical, style);

        var wizard = Read("wwwroot", "css", "pages", "reservation-wizard.css");
        var tail = wizard[wizard.LastIndexOf("@media (max-width: 575.98px)", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(physical, tail);

        var site = Read("wwwroot", "css", "site.css");
        foreach (Match rule in Regex.Matches(site, @"[^{}]*is-over-hero[^{}]*\{([^}]*)\}"))
            Assert.DoesNotMatch(physical, rule.Groups[1].Value);
    }

    [Fact]
    public void FloatingButtonsStartHiddenOnTheHomePageAndBookingBarKeepsTheHotelNameReadable()
    {
        // F1 (Codex R1 görsel kontrolü): ilk karede yüzen düğme arama düğmesiyle örtüşmesin; progressive.
        Assert.Contains("ViewData[\"HeroSearch\"] = true;", Read("Views", "Home", "Index.cshtml"));
        var layout = Read("Views", "Shared", "_Layout.cshtml");
        Assert.Contains("<div class=\"sticky-contact-buttons@(heroSearch ? \" is-over-hero\" : \"\")\">", layout);
        Assert.Contains("<noscript><style>.sticky-contact-buttons.is-over-hero { opacity: 1; visibility: visible; pointer-events: auto; }</style></noscript>", layout);
        var js = Read("wwwroot", "js", "site.js");
        Assert.Matches(@"if \(!search \|\| !\('IntersectionObserver' in window\)\) \{\s*buttons\.classList\.remove\('is-over-hero'\);", js);

        // F2: telefonda numara gizli (simge + aria-label), otel adı kelime ortasından bölünmez.
        var booking = Read("Views", "Shared", "_BookingLayout.cshtml");
        Assert.Contains("aria-label=\"@T[\"wizard.support\"]: @contactPhone\"", booking);
        Assert.Contains("<span class=\"rw-hide-xs\" dir=\"ltr\">@contactPhone</span>", booking);
        var wizard = Read("wwwroot", "css", "pages", "reservation-wizard.css");
        var tail = wizard[wizard.LastIndexOf("@media (max-width: 575.98px)", StringComparison.Ordinal)..];
        Assert.Contains(".rw-brand-name { font-size: 1rem; overflow-wrap: break-word; }", tail);
        Assert.Contains(".rw-brand { flex: 1 1 auto; }", tail);
    }

    [Fact]
    public void SetupStepAndPanelOfferTheCatalogAndPanelNoLongerWritesThePresetKey()
    {
        var step7 = Read("Views", "Setup", "Step7.cshtml");
        Assert.Contains("ThemeCatalog.Themes", step7);
        Assert.Contains("name=\"ThemeId\"", step7);
        Assert.Contains("role=\"radiogroup\"", step7);

        var panel = Read("Views", "Admin", "SiteSettings", "Index.cshtml");
        // Eski 13 kart kalktı; panel 23 renk takımını katalogdan basar (docs/THEME_PALETTES.md §6).
        Assert.Contains("ThemeCatalog.Palettes", panel);
        Assert.DoesNotContain("ThemeCatalog.LegacyPalettes", panel);
        Assert.Contains("ThemeCatalog.HeadingFonts", panel);
        Assert.Contains("data-theme-json", panel);
        Assert.DoesNotContain("hiddenPreset", panel);
        Assert.DoesNotContain("name=\"themePreset\"", panel);
        var js = Read("wwwroot", "js", "pages", "admin-sitesettings-panel.js");
        Assert.DoesNotContain("hiddenPreset", js);
        Assert.Contains("IvaThemeContrast", js);

        var controller = File.ReadAllText(Path.Combine(Web, "Controllers", "Admin", "SiteSettingsController.cs"));
        Assert.Contains("ThemeSettings.Validate", controller);
        Assert.DoesNotContain("\"theme_preset\"", controller);
    }

    private static IEnumerable<string> Colors(ThemePalette p) => [p.Primary, p.Accent, p.Bg, p.Surface, p.Text, p.Muted, p.Border];

    [Fact]
    public void ContrastMessageUsesTurkishNumberFormat()
    {
        var w = new ThemeContrastWarning("Soluk metin / sayfa zemini", ThemeCatalog.KeyMuted, 4.0, "#6A5D40");
        Assert.Equal("Soluk metin / sayfa zemini: 4,00:1 (en az 4,5). Önerilen değer: #6A5D40", w.Message);
        Assert.Equal("4.5", ThemeContrast.Minimum.ToString(CultureInfo.InvariantCulture));
    }
}
