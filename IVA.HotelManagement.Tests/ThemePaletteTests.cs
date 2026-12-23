extern alias WebHost;

using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Helpers;
using ThemeMarkup = WebHost::IVA.HotelManagement.Web.Services.ThemeMarkup;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 06.11.2026: Renk takımları (docs/THEME_PALETTES.md). Katalog belgedeki tabloyla aynı, her takım açık ve koyu modda
// okunur (kontrast ≥ 4,5), takımlar birbirinden ayrışır (ΔE00 kuralı), theme_palette_id beyaz listeden geçer ve koyu
// palet takımdan gelir; anahtarı olmayan eski kayıtlar bugünkü :root değerlerini üretir.
public sealed class ThemePaletteTests
{
    private static string Repo => IsolatedSaasHost.FindRepository();

    private static readonly string[] DocumentedIds =
    [
        "modern", "travertine", "lilac", "mono", "marine", "bordeaux",
        "heritage", "nature", "mediterranean", "sage", "olive", "terracotta", "cocoa",
        "resort", "powder", "plum", "cobalt", "aegean",
        "noir", "midnight", "petrol", "wine", "graphite",
    ];

    // ---------------------------------------------------------------- katalog

    [Fact]
    public void CatalogHasTheTwentyThreeDocumentedPalettesInFourGroups()
    {
        Assert.Equal(DocumentedIds, ThemeCatalog.Palettes.Select(p => p.Id));
        Assert.Equal(["acik", "dogal", "canli", "koyu"], ThemeCatalog.PaletteGroups.Select(g => g.Id));
        Assert.Equal([6, 7, 5, 5], ThemeCatalog.PaletteGroups.Select(g => ThemeCatalog.Palettes.Count(p => p.Group == g.Id)));
        Assert.Equal(ThemeCatalog.Palettes.Count, ThemeCatalog.Palettes.Select(p => p.Name).Distinct().Count());

        foreach (var p in ThemeCatalog.Palettes)
        {
            Assert.Same(p, ThemeCatalog.FindPalette(p.Id));
            Assert.Same(p, ThemeCatalog.FindPalette(" " + p.Id + " "));
            Assert.False(string.IsNullOrWhiteSpace(p.Name) || string.IsNullOrWhiteSpace(p.Character) || string.IsNullOrWhiteSpace(p.Fits), p.Id);
            Assert.Contains(p.DefaultMode, ThemeCatalog.Modes);
            // Koyu grup = koyu zeminle açılan takımlar.
            Assert.Equal(p.Group == "koyu", p.IsDark);
            foreach (var c in AllColors(p))
                Assert.True(ThemeContrast.IsHex(c) && c == c.ToUpperInvariant(), $"{p.Id}: {c}");
        }

        // 6 temanın varsayılan takımı aynı kimlikte ve değerleri temanınkiyle birebir (R1 görünümü değişmez).
        foreach (var t in ThemeCatalog.Themes)
        {
            var p = ThemeCatalog.DefaultPaletteOf(t);
            Assert.Equal((t.Id, t.Light, t.Dark, t.DefaultMode), (p.Id, p.Light, p.Dark, p.DefaultMode));
        }

        // Eski 13 takımın kimlikleri yeni takımlarla karışmaz; eski kayıt hiçbir takımı seçili göstermez.
        foreach (var legacy in ThemeCatalog.LegacyPalettes)
            Assert.Null(ThemeCatalog.FindPalette(legacy.Id));
        foreach (var bad in new[] { null, "", "  ", "SAGE", "sage2", "lavender", "custom" })
            Assert.Null(ThemeCatalog.FindPalette(bad));

        Assert.Equal(20, ThemeCatalog.Palettes.Count(p => p.Light.Bg != "#FFFFFF"));
    }


    // ---------------------------------------------------------------- kontrast (§4-1)

    [Fact]
    public void EveryPaletteIsReadableInLightAndDarkMode()
    {
        var min = ThemeContrast.Minimum;
        var lowest = double.MaxValue;
        foreach (var p in ThemeCatalog.Palettes)
        {
            var l = p.Light;
            var d = p.Dark;
            var accentText = ThemeSettings.AccentTextOnDark(p, l.Accent);
            var pairs = new (string Name, string Fg, string Bg)[]
            {
                ("metin/zemin", l.Text, l.Bg), ("metin/yüzey", l.Text, l.Surface),
                ("soluk/zemin", l.Muted, l.Bg), ("soluk/yüzey", l.Muted, l.Surface),
                ("ana/zemin", l.Primary, l.Bg),
                ("vurgu düğmesi", ThemeContrast.InkFor(l.Accent), l.Accent),
                ("ana düğmesi", ThemeContrast.InkFor(l.Primary), l.Primary),
                ("koyu metin/zemin", d.Text, d.Bg), ("koyu metin/yüzey", d.Text, d.Surface),
                ("koyu soluk/zemin", d.Muted, d.Bg), ("koyu soluk/yüzey", d.Muted, d.Surface),
                ("koyu vurgu metni/zemin", accentText, d.Bg), ("koyu vurgu metni/yüzey", accentText, d.Surface),
            };
            foreach (var (name, fg, bg) in pairs)
            {
                var ratio = ThemeContrast.Ratio(fg, bg);
                lowest = Math.Min(lowest, ratio);
                Assert.True(ratio >= min, $"{p.Id} {name}: {ratio:0.00}");
            }
            Assert.Empty(ThemeSettings.ContrastWarnings(p.Dark, l.Accent, l));
        }
        // Belgedeki "en düşük değer" (4,87).
        Assert.Equal(4.87, Math.Round(lowest, 2));
    }

    // ---------------------------------------------------------------- ayrışma (§4-2)

    [Fact]
    public void EveryPairDiffersByAtLeastFifteenDeltaE2000InOneKeyColor()
    {
        var closest = (Max: double.MaxValue, A: "", B: "");
        var list = ThemeCatalog.Palettes;
        for (var i = 0; i < list.Count; i++)
        for (var j = i + 1; j < list.Count; j++)
        {
            var (a, b) = (list[i], list[j]);
            // Ana ve vurgu en iyi eşleşmeyle (ana↔ana ya da ana↔vurgu); zemin, varsayılan moddaki zemin.
            var same = (P: DeltaE(a.Light.Primary, b.Light.Primary), V: DeltaE(a.Light.Accent, b.Light.Accent));
            var cross = (P: DeltaE(a.Light.Primary, b.Light.Accent), V: DeltaE(a.Light.Accent, b.Light.Primary));
            var best = same.P + same.V <= cross.P + cross.V ? same : cross;
            var ground = DeltaE(Ground(a), Ground(b));
            var max = Math.Max(Math.Max(best.P, best.V), ground);
            Assert.True(max >= 15, $"{a.Id} ~ {b.Id}: ana {best.P:0.0}, vurgu {best.V:0.0}, zemin {ground:0.0}");
            if (max < closest.Max) closest = (max, a.Id, b.Id);
        }
        // Belgedeki en yakın çift: traverten ~ fildişi, 15,1.
        Assert.Equal(("travertine", "mono", 15.1), (closest.A, closest.B, Math.Round(closest.Max, 1)));

        static string Ground(ColorPalette p) => p.IsDark ? p.Dark.Bg : p.Light.Bg;
    }

    [Theory]
    // Sharma, Wu, Dalal (2005) CIEDE2000 test verisinden: sRGB'ye çevrilmeden doğrudan Lab ile.
    [InlineData(50.0, 2.6772, -79.7751, 50.0, 0.0, -82.7485, 2.0425)]
    [InlineData(50.0, 0.0, 0.0, 50.0, -1.0, 2.0, 2.3669)]
    [InlineData(50.0, 2.5, 0.0, 73.0, 25.0, -18.0, 27.1492)]
    [InlineData(22.7233, 20.0904, -46.694, 23.0331, 14.973, -42.5619, 2.0373)]
    public void DeltaE2000MatchesTheReferenceData(double l1, double a1, double b1, double l2, double a2, double b2, double expected)
    {
        Assert.Equal(expected, Math.Round(DeltaE((l1, a1, b1), (l2, a2, b2)), 4));
    }

    // ---------------------------------------------------------------- çözümleme ve beyaz liste (§2, §7)

    private static Dictionary<string, string?> Settings(params IReadOnlyDictionary<string, string>[] parts)
    {
        var settings = new Dictionary<string, string?>();
        foreach (var part in parts)
            foreach (var (k, v) in part) settings[k] = v;
        return settings;
    }

    private static string DarkBlock(ResolvedTheme theme) =>
        ThemeMarkup.Variables(theme).ToString()!.Split(":root[data-mode=\"dark\"]")[1];

    [Fact]
    public void ChosenPaletteSuppliesTheLightColorsTheModeAndTheDarkPaletteWithAnyLayoutTheme()
    {
        foreach (var t in ThemeCatalog.Themes)
        foreach (var p in ThemeCatalog.Palettes)
        {
            var theme = ThemeSettings.Resolve(Settings(ThemeSettings.ValuesOf(t), ThemeSettings.ValuesOf(p)));
            Assert.Empty(theme.InvalidKeys);
            Assert.Same(p, theme.Palette);
            Assert.Equal((t.Id, p.Light, p.Dark, p.DefaultMode), (theme.Id, theme.Light, theme.Dark, theme.Mode));
            // Yerleşim, font ve köşe temadan.
            Assert.Equal((t.Layout, t.HeadingFont, t.ButtonRadius), (theme.Layout, theme.HeadingFont, theme.ButtonRadius));
            var dark = DarkBlock(theme);
            Assert.Contains($"    --iva-bg: {p.Dark.Bg};\n", dark);
            Assert.Contains($"    --iva-surface: {p.Dark.Surface};\n", dark);
            Assert.Contains($"    --iva-dark-deep: {p.Dark.Deep};\n", dark);
            Assert.Contains($"    --iva-dark-field: {p.Dark.Field};\n", dark);
            Assert.Contains($"    --iva-accent-text: {p.Dark.AccentOnDark ?? p.Light.Accent};\n", dark);
            Assert.Empty(ThemeSettings.ContrastWarnings(theme));
        }

        // Yalnız theme_palette_id yazılmış kayıt: renkler ve mod takımdan.
        var bare = ThemeSettings.Resolve(new Dictionary<string, string?> { [ThemeCatalog.KeyPaletteId] = "wine" });
        var wine = ThemeCatalog.FindPalette("wine")!;
        Assert.Equal((ThemeCatalog.DefaultId, wine.Light, wine.Dark, ThemeCatalog.ModeDark), (bare.Id, bare.Light, bare.Dark, bare.Mode));
    }

    [Fact]
    public void HotelsOwnColorsStayAndTheDarkPaletteKeepsComingFromThePalette()
    {
        // Otel takımı seçip bir rengi elle değiştirir: theme_palette_id kalır, koyu palet takımdan gelir.
        var mono = ThemeCatalog.FindPalette("mono")!;
        var values = Settings(ThemeSettings.ValuesOf(ThemeCatalog.Find("modern")!), ThemeSettings.ValuesOf(mono));
        Assert.Equal("#8F8F8F", ThemeSettings.Resolve(values).AccentTextDark);
        values[ThemeCatalog.KeyAccent] = "#F2C94C";
        values[ThemeCatalog.KeyMode] = ThemeCatalog.ModeLight;
        var edited = ThemeSettings.Resolve(values);
        Assert.Same(mono, edited.Palette);
        Assert.Equal(mono.Dark, edited.Dark);
        Assert.Equal("#F2C94C", edited.AccentTextDark);
        Assert.Contains("    --iva-accent-text: #F2C94C;\n", DarkBlock(edited));

        // Takımın koyu zemininde okunmayan vurgu: uyarı takımın koyu zeminine göre.
        values[ThemeCatalog.KeyAccent] = "#202020";
        var warning = Assert.Single(ThemeSettings.ContrastWarnings(ThemeSettings.Resolve(values)));
        Assert.Equal(ThemeCatalog.KeyAccent, warning.Key);
        Assert.True(ThemeContrast.Ratio(warning.Suggested, mono.Dark.Bg) >= ThemeContrast.Minimum);
    }

    [Fact]
    public void RecordsWithoutPaletteIdProduceTheSameRootValuesAsBefore()
    {
        // Tema seçimi artık temanın takımını da yazar; takımlı ve takımsız kayıt aynı CSS'i üretir.
        foreach (var t in ThemeCatalog.Themes)
        {
            var withPalette = Settings(ThemeSettings.ValuesOf(t));
            Assert.Equal(t.Id, withPalette[ThemeCatalog.KeyPaletteId]);
            var without = new Dictionary<string, string?>(withPalette);
            without.Remove(ThemeCatalog.KeyPaletteId);
            var old = ThemeSettings.Resolve(without);
            Assert.Null(old.Palette);
            Assert.Equal(t.Dark, old.Dark);
            Assert.Equal(ThemeMarkup.Variables(old).ToString(), ThemeMarkup.Variables(ThemeSettings.Resolve(withPalette)).ToString());
        }

        // Eski 13 takımla kayıtlı oteller ve Ceviz (Kahve, Raleway/Nunito, 9/12 px): koyu palet Heritage temasından.
        foreach (var legacy in ThemeCatalog.LegacyPalettes)
        {
            var c = legacy.Colors;
            var theme = ThemeSettings.Resolve(new Dictionary<string, string?>
            {
                [ThemeCatalog.KeyPrimary] = c.Primary, [ThemeCatalog.KeyAccent] = c.Accent, [ThemeCatalog.KeyBg] = c.Bg,
                [ThemeCatalog.KeySurface] = c.Surface, [ThemeCatalog.KeyText] = c.Text, [ThemeCatalog.KeyMuted] = c.Muted,
                [ThemeCatalog.KeyBorder] = c.Border, [ThemeCatalog.KeyLegacyPreset] = legacy.Id,
                [ThemeCatalog.KeyFontHeading] = "Raleway", [ThemeCatalog.KeyFontBody] = "Nunito",
                [ThemeCatalog.KeyButtonRadius] = "9px", [ThemeCatalog.KeyCardRadius] = "12px", [ThemeCatalog.KeyMode] = "light",
            });
            Assert.Null(theme.Palette);
            Assert.Empty(theme.InvalidKeys);
            Assert.Equal((c, ThemeCatalog.Default.Dark), (theme.Light, theme.Dark));
            var css = ThemeMarkup.Variables(theme).ToString()!;
            Assert.Equal(
                $":root {{\n    --iva-primary: {c.Primary};\n    --iva-accent: {c.Accent};\n    --iva-bg: {c.Bg};\n    --iva-surface: {c.Surface};\n" +
                $"    --iva-text: {c.Text};\n    --iva-text-muted: {c.Muted};\n    --iva-border: {c.Border};\n" +
                $"    --iva-primary-ink: {ThemeContrast.InkFor(c.Primary)};\n    --iva-accent-ink: {ThemeContrast.InkFor(c.Accent)};\n" +
                $"    --iva-accent-text: {c.Accent};\n    --iva-font-heading: 'Raleway', Georgia, serif;\n" +
                $"    --iva-font-body: 'Nunito', system-ui, sans-serif;\n    --iva-btn-radius: 9px;\n    --iva-card-radius: 12px;\n}}\n" +
                ":root[data-mode=\"dark\"] {\n    color-scheme: dark;\n    --iva-bg: #15100B;\n    --iva-surface: #1F1710;\n" +
                "    --iva-text: #F0E8DC;\n    --iva-text-muted: #A89070;\n    --iva-border: #3A2E22;\n    --iva-dark-deep: #0D0905;\n" +
                $"    --iva-dark-field: #2A2018;\n    --iva-accent-text: {c.Accent};\n}}",
                css);
        }
    }

    [Fact]
    public void UnknownPaletteIdIsIgnoredOnReadAndRejectedOnSave()
    {
        foreach (var bad in new[] { "nope", "lavender", "SAGE", "sage;}</style>" })
        {
            var theme = ThemeSettings.Resolve(new Dictionary<string, string?> { [ThemeCatalog.KeyThemeId] = "nature", [ThemeCatalog.KeyPaletteId] = bad });
            Assert.Null(theme.Palette);
            Assert.Equal([ThemeCatalog.KeyPaletteId], theme.InvalidKeys);
            Assert.Equal(ThemeCatalog.Find("nature")!.Dark, theme.Dark);
            Assert.DoesNotContain("<", ThemeMarkup.Variables(theme).ToString());

            var input = ValidInput() with { PaletteId = bad };
            var result = ThemeSettings.Validate(input);
            Assert.False(result.IsValid);
            Assert.Contains("Renk takımı listedeki seçeneklerden biri olmalı.", result.Errors);
            Assert.Empty(result.Values);
        }

        var ok = ThemeSettings.Validate(ValidInput() with { PaletteId = " petrol " });
        Assert.True(ok.IsValid, string.Join(" ", ok.Errors));
        Assert.Equal("petrol", ok.Values[ThemeCatalog.KeyPaletteId]);
        // Boş takım: anahtar yazılmaz (kayıtlı değer olduğu gibi kalır).
        Assert.False(ThemeSettings.Validate(ValidInput() with { PaletteId = "" }).Values.ContainsKey(ThemeCatalog.KeyPaletteId));

        var values = ThemeSettings.ValuesOf(ThemeCatalog.FindPalette("graphite")!);
        Assert.Equal(
            new[] { ThemeCatalog.KeyPaletteId, ThemeCatalog.KeyPrimary, ThemeCatalog.KeyAccent, ThemeCatalog.KeyBg, ThemeCatalog.KeySurface,
                    ThemeCatalog.KeyText, ThemeCatalog.KeyMuted, ThemeCatalog.KeyBorder, ThemeCatalog.KeyMode }.Order(),
            values.Keys.Order());
        Assert.Equal(ThemeCatalog.ModeDark, values[ThemeCatalog.KeyMode]);

        static ThemeInput ValidInput()
        {
            var c = ThemeCatalog.Default.Light;
            return new ThemeInput(null, c.Primary, c.Accent, c.Bg, c.Surface, c.Text, c.Muted, c.Border, "Playfair Display", "Inter", "4", "12", "light");
        }
    }

    // ---------------------------------------------------------------- panel ve sihirbaz kaynağı (§6, §8)

    [Fact]
    public void PanelAndSetupOfferThePalettesAccessiblyAndTheOldCardsAreGone()
    {
        var web = Path.Combine(Repo, "IVA.HotelManagement.Web");
        var panel = File.ReadAllText(Path.Combine(web, "Views", "Admin", "SiteSettings", "Index.cshtml"));
        Assert.Contains("ThemeCatalog.Palettes.Where(p => p.Group == group.Id)", panel);
        Assert.Contains("<button type=\"button\" class=\"palette-card\" data-palette=\"@palette.Id\"", panel);
        Assert.Contains("aria-pressed=\"@(isSelected ? \"true\" : \"false\")\"", panel);
        Assert.Contains("data-palette-filter=\"all\" aria-pressed=\"true\">Tümü</button>", panel);
        Assert.Contains("name=\"paletteId\"", panel);
        Assert.Contains("aria-live=\"polite\"", panel);
        foreach (var gone in new[] { "LegacyPalettes", "MatchLegacy", "preset-card", "data-preset", "markCustom", "customBadge" })
            Assert.DoesNotContain(gone, panel);

        var js = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "pages", "admin-sitesettings-panel.js"));
        Assert.Contains("THEME.palettes", js);
        Assert.Contains("THEME.themeDark", js);
        Assert.Contains("p.mode === 'dark' ? 'modeDark' : 'modeLight'", js);
        foreach (var gone in new[] { "selectPreset", "markCustom", "customBadge", "preset-card" })
            Assert.DoesNotContain(gone, js);

        // Kart CSS'i: yalnız mantıksal özellikler; telefonda yatay şerit ve 150 px kart, masaüstünde en az 170 px ızgara.
        var css = File.ReadAllText(Path.Combine(web, "wwwroot", "css", "pages", "admin-sitesettings.css"));
        var start = css.IndexOf("/* ===== Renk takımları", StringComparison.Ordinal);
        var block = css[start..css.IndexOf("/* ===== Hero slaytları", StringComparison.Ordinal)];
        Assert.DoesNotMatch(Physical, block);
        Assert.Contains("minmax(170px, 1fr)", block);
        Assert.Contains("flex: 0 0 150px;", block);
        Assert.Contains("scroll-snap-type: inline mandatory;", block);
        Assert.DoesNotContain(".preset-", css);

        var step7 = File.ReadAllText(Path.Combine(web, "Views", "Setup", "Step7.cshtml"));
        Assert.Contains("ThemeCatalog.PaletteGroups", step7);
        Assert.Contains("name=\"ThemePaletteId\"", step7);
        Assert.Contains("aria-labelledby=\"setup-palette-title\"", step7);
        var style = Regex.Match(step7, "<style>(.*?)</style>", RegexOptions.Singleline).Groups[1].Value;
        Assert.DoesNotMatch(Physical, style);
    }

    private static readonly Regex Physical = new(
        @"(?<![-\w])(margin|padding|border)-(left|right|top|bottom)\b|(?<![-\w])(left|right|top|bottom)\s*:|text-align:\s*(left|right)|(?<![-\w(])(width|height|min-width|max-width|min-height|max-height)\s*:",
        RegexOptions.IgnoreCase);

    // ---------------------------------------------------------------- yardımcılar

    private static IEnumerable<string> AllColors(ColorPalette p) =>
    [
        p.Light.Primary, p.Light.Accent, p.Light.Bg, p.Light.Surface, p.Light.Text, p.Light.Muted, p.Light.Border,
        p.Dark.Bg, p.Dark.Surface, p.Dark.Text, p.Dark.Muted, p.Dark.Border, p.Dark.Deep, p.Dark.Field,
        .. new[] { p.Dark.AccentOnDark }.OfType<string>(),
    ];

    private static double DeltaE(string a, string b) => DeltaE(Lab(a), Lab(b));

    /// <summary>sRGB (D65) → CIELAB; belgedeki hesapla aynı katsayılar.</summary>
    private static (double L, double A, double B) Lab(string hex)
    {
        double Ch(int i)
        {
            var c = Convert.ToInt32(hex.Substring(1 + i * 2, 2), 16) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        var (r, g, b) = (Ch(0), Ch(1), Ch(2));
        var x = (0.4124564 * r + 0.3575761 * g + 0.1804375 * b) / 0.95047;
        var y = 0.2126729 * r + 0.7151522 * g + 0.0721750 * b;
        var z = (0.0193339 * r + 0.1191920 * g + 0.9503041 * b) / 1.08883;
        static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
        var (fx, fy, fz) = (F(x), F(y), F(z));
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    /// <summary>CIEDE2000 (Sharma, Wu, Dalal 2005).</summary>
    private static double DeltaE((double L, double A, double B) c1, (double L, double A, double B) c2)
    {
        static double Rad(double d) => d * Math.PI / 180;
        static double Deg(double r) => r * 180 / Math.PI;
        var (l1, a1, b1) = c1;
        var (l2, a2, b2) = c2;
        var cBar = (Math.Sqrt(a1 * a1 + b1 * b1) + Math.Sqrt(a2 * a2 + b2 * b2)) / 2;
        var g = 0.5 * (1 - Math.Sqrt(Math.Pow(cBar, 7) / (Math.Pow(cBar, 7) + Math.Pow(25, 7))));
        var (a1p, a2p) = ((1 + g) * a1, (1 + g) * a2);
        var (c1p, c2p) = (Math.Sqrt(a1p * a1p + b1 * b1), Math.Sqrt(a2p * a2p + b2 * b2));
        var h1p = (Deg(Math.Atan2(b1, a1p)) + 360) % 360;
        var h2p = (Deg(Math.Atan2(b2, a2p)) + 360) % 360;
        var dL = l2 - l1;
        var dC = c2p - c1p;
        double dh = 0;
        if (c1p * c2p != 0)
        {
            dh = h2p - h1p;
            if (dh > 180) dh -= 360;
            else if (dh < -180) dh += 360;
        }
        var dH = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(Rad(dh / 2));
        var lBar = (l1 + l2) / 2;
        var cBarP = (c1p + c2p) / 2;
        double hBar;
        if (c1p * c2p == 0) hBar = h1p + h2p;
        else if (Math.Abs(h1p - h2p) <= 180) hBar = (h1p + h2p) / 2;
        else if (h1p + h2p < 360) hBar = (h1p + h2p + 360) / 2;
        else hBar = (h1p + h2p - 360) / 2;
        var t = 1 - 0.17 * Math.Cos(Rad(hBar - 30)) + 0.24 * Math.Cos(Rad(2 * hBar))
                + 0.32 * Math.Cos(Rad(3 * hBar + 6)) - 0.20 * Math.Cos(Rad(4 * hBar - 63));
        var dTheta = 30 * Math.Exp(-Math.Pow((hBar - 275) / 25, 2));
        var rc = 2 * Math.Sqrt(Math.Pow(cBarP, 7) / (Math.Pow(cBarP, 7) + Math.Pow(25, 7)));
        var sl = 1 + 0.015 * Math.Pow(lBar - 50, 2) / Math.Sqrt(20 + Math.Pow(lBar - 50, 2));
        var sc = 1 + 0.045 * cBarP;
        var sh = 1 + 0.015 * cBarP * t;
        var rt = -Math.Sin(Rad(2 * dTheta)) * rc;
        return Math.Sqrt(Math.Pow(dL / sl, 2) + Math.Pow(dC / sc, 2) + Math.Pow(dH / sh, 2) + rt * (dC / sc) * (dH / sh));
    }
}
