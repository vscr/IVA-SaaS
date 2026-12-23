using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Ayarlardan çözülmüş, doğrulanmış tema (docs/THEME_REDESIGN.md §1.3). Bütün değerler beyaz listeden geçmiştir;
/// Razor ve e-postalar yalnız bunları basar.
/// </summary>
public sealed record ResolvedTheme(
    ThemeDefinition Theme,
    ColorPalette? Palette,
    ThemePalette Light,
    ThemeDarkPalette Dark,
    string HeadingFont,
    string BodyFont,
    int ButtonRadius,
    int CardRadius,
    string Mode,
    ThemeLayout Layout,
    IReadOnlyList<HomeSection> HomeSections,
    int? HomeIntroPageId,
    string? LegacyPreset,
    IReadOnlyList<string> InvalidKeys)
{
    public string Id => Theme.Id;
    public bool IsDark => Mode == ThemeCatalog.ModeDark;

    /// <summary>Ana renk zeminindeki yazı (beyaz / koyu mürekkep, kontrastı yüksek olan).</summary>
    public string PrimaryInk => ThemeContrast.InkFor(Light.Primary);

    /// <summary>Vurgu rengi zeminindeki yazı.</summary>
    public string AccentInk => ThemeContrast.InkFor(Light.Accent);

    /// <summary>
    /// Koyu modda metin olarak kullanılan vurgu: takımın (takım yoksa temanın) kendi vurgusu duruyorsa onun koyu tonu,
    /// yoksa otelin vurgusu.
    /// </summary>
    public string AccentTextDark => ThemeSettings.AccentTextOnDark(Dark, DefaultAccent, Light.Accent);

    /// <summary>Koyu paletin ait olduğu vurgu: seçili takımın, takım yoksa temanın açık vurgusu.</summary>
    public string DefaultAccent => Palette?.Light.Accent ?? Theme.Light.Accent;

    public string ButtonRadiusCss => ThemeSettings.Px(ButtonRadius);
    public string CardRadiusCss => ThemeSettings.Px(CardRadius);

    public string GoogleFontsUrl => ThemeSettings.GoogleFontsUrl(HeadingFont, BodyFont);
}

/// <summary>Panelde ve kayıt mesajında gösterilen okunabilirlik uyarısı (kaydı engellemez, karar §12-3).</summary>
public sealed record ThemeContrastWarning(string Label, string Key, double Ratio, string Suggested)
{
    public string Message => string.Format(CultureInfo.GetCultureInfo("tr-TR"),
        "{0}: {1:0.00}:1 (en az 4,5). Önerilen değer: {2}", Label, Ratio, Suggested);
}

/// <summary>Panelden ya da sihirbazdan gelen ham değerler; null olan isteğe bağlı alan yazılmaz.</summary>
public sealed record ThemeInput(
    string? ThemeId = null,
    string? Primary = null, string? Accent = null, string? Bg = null, string? Surface = null,
    string? Text = null, string? Muted = null, string? Border = null,
    string? FontHeading = null, string? FontBody = null,
    string? ButtonRadius = null, string? CardRadius = null, string? Mode = null,
    string? LayoutHeader = null, string? LayoutHero = null, string? LayoutHomeRooms = null, string? LayoutRoomList = null,
    string? HomeSections = null,
    string? PaletteId = null);

public sealed record ThemeValidationResult(IReadOnlyList<string> Errors, IReadOnlyDictionary<string, string> Values)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Tema ayarlarının okunması (eski kayıt eşlemesiyle, §6) ve yazılmadan önce doğrulanması (beyaz liste, §7).
/// Saf kod: Web'deki <c>ThemeResolver</c> ve e-posta bildirimi aynı kuralı kullanır.
/// </summary>
public static partial class ThemeSettings
{
    [GeneratedRegex(@"^\s*(\d{1,3})\s*(px)?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex RadiusPattern();

    public static string Px(int value) => value.ToString(CultureInfo.InvariantCulture) + "px";

    public static string GoogleFontsUrl(string heading, string body) =>
        "https://fonts.googleapis.com/css2?"
        + string.Join("&", new[] { heading, body }.Distinct()
            .Select(f => $"family={Uri.EscapeDataString(f)}:wght@300;400;500;600;700"))
        + "&display=swap";

    public static string AccentTextOnDark(ThemeDefinition theme, string accent) =>
        AccentTextOnDark(theme.Dark, theme.Light.Accent, accent);

    public static string AccentTextOnDark(ColorPalette palette, string accent) =>
        AccentTextOnDark(palette.Dark, palette.Light.Accent, accent);

    /// <summary>Koyu paletin <c>AccentOnDark</c>'ı yalnız otel kendi vurgusunu değiştirmediyse kullanılır.</summary>
    public static string AccentTextOnDark(ThemeDarkPalette dark, string defaultAccent, string accent) =>
        dark.AccentOnDark is { } onDark && string.Equals(accent, defaultAccent, StringComparison.OrdinalIgnoreCase)
            ? onDark
            : accent;

    /// <summary>
    /// Ayarlardan tema. Eksik anahtar temanın varsayılanına, bozuk değer de (yalnız o alan) varsayılana düşer ve
    /// <see cref="ResolvedTheme.InvalidKeys"/>'e yazılır. theme_id yoksa Heritage Klasik: eski otellerin kayıtlı renk,
    /// font, köşe ve modları aynen korunur, yerleşim bugünkü (Heritage) varyantlardır. theme_palette_id varsa koyu palet
    /// (ve eksik renklerle modun varsayılanı) takımdan, yoksa temadan gelir (docs/THEME_PALETTES.md §2, §7).
    /// </summary>
    public static ResolvedTheme Resolve(IReadOnlyDictionary<string, string?> settings)
    {
        var invalid = new List<string>();

        string? Raw(string key) =>
            settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var themeRaw = Raw(ThemeCatalog.KeyThemeId);
        var theme = ThemeCatalog.Find(themeRaw);
        if (theme == null)
        {
            if (themeRaw != null) invalid.Add(ThemeCatalog.KeyThemeId);
            theme = ThemeCatalog.Default;
        }

        var paletteRaw = Raw(ThemeCatalog.KeyPaletteId);
        var palette = ThemeCatalog.FindPalette(paletteRaw);
        if (palette == null && paletteRaw != null) invalid.Add(ThemeCatalog.KeyPaletteId);

        string Color(string key, string fallback)
        {
            var raw = Raw(key);
            if (raw == null) return fallback;
            var normalized = ThemeContrast.Normalize(raw);
            if (normalized != null) return normalized;
            invalid.Add(key);
            return fallback;
        }

        string Pick(string key, IReadOnlyList<string> allowed, string fallback)
        {
            var raw = Raw(key);
            if (raw == null) return fallback;
            var match = allowed.FirstOrDefault(a => string.Equals(a, raw, StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
            invalid.Add(key);
            return fallback;
        }

        int Radius(string key, int max, int fallback)
        {
            var raw = Raw(key);
            if (raw == null) return fallback;
            if (TryParseRadius(raw, max, out var value)) return value;
            invalid.Add(key);
            return fallback;
        }

        var d = palette?.Light ?? theme.Light;
        var light = new ThemePalette(
            Color(ThemeCatalog.KeyPrimary, d.Primary),
            Color(ThemeCatalog.KeyAccent, d.Accent),
            Color(ThemeCatalog.KeyBg, d.Bg),
            Color(ThemeCatalog.KeySurface, d.Surface),
            Color(ThemeCatalog.KeyText, d.Text),
            Color(ThemeCatalog.KeyMuted, d.Muted),
            Color(ThemeCatalog.KeyBorder, d.Border));

        var layout = new ThemeLayout(
            Pick(ThemeCatalog.KeyLayoutHeader, ThemeCatalog.HeaderVariants, theme.Layout.Header),
            Pick(ThemeCatalog.KeyLayoutHero, ThemeCatalog.HeroVariants, theme.Layout.Hero),
            Pick(ThemeCatalog.KeyLayoutHomeRooms, ThemeCatalog.HomeRoomsVariants, theme.Layout.HomeRooms),
            Pick(ThemeCatalog.KeyLayoutRoomList, ThemeCatalog.RoomListVariants, theme.Layout.RoomList));

        var sectionsRaw = Raw(ThemeCatalog.KeyHomeSections);
        IReadOnlyList<HomeSection> sections = ThemeCatalog.DefaultHomeSections;
        if (sectionsRaw != null)
        {
            if (TryParseSections(sectionsRaw, strict: false, out var parsed, out _)) sections = parsed;
            else invalid.Add(ThemeCatalog.KeyHomeSections);
        }

        int? introPageId = null;
        if (Raw(ThemeCatalog.KeyHomeIntroPageId) is { } introRaw)
        {
            if (int.TryParse(introRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0) introPageId = pid;
            else invalid.Add(ThemeCatalog.KeyHomeIntroPageId);
        }

        var legacy = Raw(ThemeCatalog.KeyLegacyPreset);
        var legacyPreset = legacy == "custom" || ThemeCatalog.FindLegacy(legacy) != null ? legacy : null;

        return new ResolvedTheme(
            theme,
            palette,
            light,
            palette?.Dark ?? theme.Dark,
            Pick(ThemeCatalog.KeyFontHeading, ThemeCatalog.HeadingFonts, theme.HeadingFont),
            Pick(ThemeCatalog.KeyFontBody, ThemeCatalog.BodyFonts, theme.BodyFont),
            Radius(ThemeCatalog.KeyButtonRadius, ThemeCatalog.MaxButtonRadius, theme.ButtonRadius),
            Radius(ThemeCatalog.KeyCardRadius, ThemeCatalog.MaxCardRadius, theme.CardRadius),
            Pick(ThemeCatalog.KeyMode, ThemeCatalog.Modes, palette?.DefaultMode ?? theme.DefaultMode),
            layout,
            sections,
            introPageId,
            legacyPreset,
            invalid);
    }

    public static bool TryParseRadius(string? raw, int max, out int value)
    {
        value = 0;
        var m = raw == null ? null : RadiusPattern().Match(raw);
        return m is { Success: true }
               && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out value)
               && value >= 0 && value <= max;
    }

    /// <summary>
    /// home_sections JSON'u. Sıkı modda (kayıt) bilinmeyen kimlik, tekrar ya da 10'dan fazla öğe hatadır; okumada
    /// bilinmeyenler atılır. İki modda da eksikler varsayılan konumlarında kapalı eklenir, hero başa sabitlenir ve açıktır.
    /// </summary>
    public static bool TryParseSections(string raw, bool strict, out IReadOnlyList<HomeSection> sections, out string? error)
    {
        sections = ThemeCatalog.DefaultHomeSections;
        error = null;
        List<HomeSection> items;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { error = "Ana sayfa bölümleri bir liste olmalı."; return false; }
            if (doc.RootElement.GetArrayLength() > ThemeCatalog.MaxHomeSections)
            {
                error = $"Ana sayfa bölümleri en çok {ThemeCatalog.MaxHomeSections} öğe olabilir.";
                return false;
            }
            items = new List<HomeSection>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object
                    || !el.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                {
                    error = "Ana sayfa bölümü kimliği eksik.";
                    return false;
                }
                var on = el.TryGetProperty("on", out var onEl) && onEl.ValueKind == JsonValueKind.True;
                items.Add(new HomeSection(idEl.GetString()!, on));
            }
        }
        catch (JsonException)
        {
            error = "Ana sayfa bölümleri okunamadı.";
            return false;
        }

        var result = new List<HomeSection>();
        foreach (var item in items)
        {
            if (!ThemeCatalog.HomeSectionIds.Contains(item.Id))
            {
                if (strict) { error = $"Bilinmeyen ana sayfa bölümü: {item.Id}"; return false; }
                continue;
            }
            if (result.Any(r => r.Id == item.Id))
            {
                if (strict) { error = $"Ana sayfa bölümü iki kez verildi: {item.Id}"; return false; }
                continue;
            }
            result.Add(item);
        }

        // Eksikler varsayılan konumlarında kapalı.
        for (var i = 0; i < ThemeCatalog.DefaultHomeSections.Count; i++)
        {
            var id = ThemeCatalog.DefaultHomeSections[i].Id;
            if (result.All(r => r.Id != id)) result.Insert(Math.Min(i, result.Count), new HomeSection(id, false));
        }

        result.RemoveAll(r => r.Id == "hero");
        result.Insert(0, new HomeSection("hero", true));
        sections = result;
        return true;
    }

    public static string SerializeSections(IEnumerable<HomeSection> sections) =>
        JsonSerializer.Serialize(sections.Select(s => new { id = s.Id, on = s.On }));

    /// <summary>
    /// Beyaz liste (§7). Hata varsa hiçbir değer yazılmamalı; geçerliyse <see cref="ThemeValidationResult.Values"/>
    /// yazılacak normalize değerleri (renk büyük harf #RRGGBB, yarıçap "Npx") taşır. Renkler, fontlar, yarıçaplar ve
    /// mod zorunludur; tema, yerleşim ve bölümler verilmişse doğrulanıp yazılır.
    /// </summary>
    public static ThemeValidationResult Validate(ThemeInput input)
    {
        var errors = new List<string>();
        var values = new Dictionary<string, string>();

        void Color(string key, string label, string? raw)
        {
            var v = raw?.Trim();
            if (ThemeContrast.IsHex(v)) values[key] = v!.ToUpperInvariant();
            else errors.Add($"{label} #RRGGBB biçiminde olmalı.");
        }

        void Choice(string key, string label, string? raw, IReadOnlyList<string> allowed, bool required)
        {
            var v = raw?.Trim();
            if (string.IsNullOrEmpty(v))
            {
                if (required) errors.Add($"{label} seçilmeli.");
                return;
            }
            var match = allowed.FirstOrDefault(a => a == v);
            if (match != null) values[key] = match;
            else errors.Add($"{label} listedeki seçeneklerden biri olmalı.");
        }

        void Radius(string key, string label, string? raw, int max)
        {
            if (TryParseRadius(raw, max, out var r)) values[key] = Px(r);
            else errors.Add($"{label} 0–{max} arasında bir tam sayı olmalı.");
        }

        Choice(ThemeCatalog.KeyThemeId, "Tema", input.ThemeId, ThemeCatalog.Themes.Select(t => t.Id).ToList(), required: false);
        Choice(ThemeCatalog.KeyPaletteId, "Renk takımı", input.PaletteId, ThemeCatalog.Palettes.Select(p => p.Id).ToList(), required: false);
        Color(ThemeCatalog.KeyPrimary, "Ana renk", input.Primary);
        Color(ThemeCatalog.KeyAccent, "Vurgu rengi", input.Accent);
        Color(ThemeCatalog.KeyBg, "Arka plan", input.Bg);
        Color(ThemeCatalog.KeySurface, "Yüzey rengi", input.Surface);
        Color(ThemeCatalog.KeyText, "Ana metin", input.Text);
        Color(ThemeCatalog.KeyMuted, "İkincil metin", input.Muted);
        Color(ThemeCatalog.KeyBorder, "Kenarlık", input.Border);
        Choice(ThemeCatalog.KeyFontHeading, "Başlık fontu", input.FontHeading, ThemeCatalog.HeadingFonts, required: true);
        Choice(ThemeCatalog.KeyFontBody, "Gövde fontu", input.FontBody, ThemeCatalog.BodyFonts, required: true);
        Radius(ThemeCatalog.KeyButtonRadius, "Düğme köşe yuvarlaklığı", input.ButtonRadius, ThemeCatalog.MaxButtonRadius);
        Radius(ThemeCatalog.KeyCardRadius, "Kart köşe yuvarlaklığı", input.CardRadius, ThemeCatalog.MaxCardRadius);
        Choice(ThemeCatalog.KeyMode, "Tema modu", input.Mode, ThemeCatalog.Modes, required: true);
        Choice(ThemeCatalog.KeyLayoutHeader, "Üst menü yerleşimi", input.LayoutHeader, ThemeCatalog.HeaderVariants, required: false);
        Choice(ThemeCatalog.KeyLayoutHero, "Hero yerleşimi", input.LayoutHero, ThemeCatalog.HeroVariants, required: false);
        Choice(ThemeCatalog.KeyLayoutHomeRooms, "Ana sayfa oda yerleşimi", input.LayoutHomeRooms, ThemeCatalog.HomeRoomsVariants, required: false);
        Choice(ThemeCatalog.KeyLayoutRoomList, "Oda listesi yerleşimi", input.LayoutRoomList, ThemeCatalog.RoomListVariants, required: false);

        if (!string.IsNullOrWhiteSpace(input.HomeSections))
        {
            if (TryParseSections(input.HomeSections, strict: true, out var sections, out var error))
                values[ThemeCatalog.KeyHomeSections] = SerializeSections(sections);
            else
                errors.Add(error!);
        }

        return new ThemeValidationResult(errors, errors.Count == 0 ? values : new Dictionary<string, string>());
    }

    /// <summary>Okunabilirlik eşiğinin altındaki çiftler (§3.2); her biri için aynı tonda önerilen değer.</summary>
    public static IReadOnlyList<ThemeContrastWarning> ContrastWarnings(ThemeDefinition theme, ThemePalette light) =>
        ContrastWarnings(theme.Dark, theme.Light.Accent, light);

    /// <summary>Çözülmüş tema: koyu mod uyarısı sitede basılan koyu palete (takımın ya da temanın) göre.</summary>
    public static IReadOnlyList<ThemeContrastWarning> ContrastWarnings(ResolvedTheme theme) =>
        ContrastWarnings(theme.Dark, theme.DefaultAccent, theme.Light);

    public static IReadOnlyList<ThemeContrastWarning> ContrastWarnings(ThemeDarkPalette dark, string defaultAccent, ThemePalette light)
    {
        var warnings = new List<ThemeContrastWarning>();
        var min = ThemeContrast.Minimum;

        var textBg = ThemeContrast.Ratio(light.Text, light.Bg);
        if (textBg < min)
            warnings.Add(new("Ana metin / sayfa zemini", ThemeCatalog.KeyText, textBg, ThemeContrast.Suggest(light.Text, light.Bg)));

        var mutedBg = ThemeContrast.Ratio(light.Muted, light.Bg);
        var mutedSurface = ThemeContrast.Ratio(light.Muted, light.Surface);
        if (mutedBg < min || mutedSurface < min)
        {
            // Öneri iki zeminde de eşiği geçmeli.
            var suggested = ThemeContrast.Suggest(ThemeContrast.Suggest(light.Muted, light.Bg), light.Surface);
            if (ThemeContrast.Ratio(suggested, light.Bg) < min) suggested = ThemeContrast.Suggest(suggested, light.Bg);
            if (mutedBg < min) warnings.Add(new("Soluk metin / sayfa zemini", ThemeCatalog.KeyMuted, mutedBg, suggested));
            if (mutedSurface < min) warnings.Add(new("Soluk metin / yüzey", ThemeCatalog.KeyMuted, mutedSurface, suggested));
        }

        var accentText = AccentTextOnDark(dark, defaultAccent, light.Accent);
        var accentDark = ThemeContrast.Ratio(accentText, dark.Bg);
        if (accentDark < min)
            warnings.Add(new("Koyu mod: vurgu metni / koyu zemin", ThemeCatalog.KeyAccent, accentDark,
                ThemeContrast.Suggest(accentText, dark.Bg)));

        return warnings;
    }

    /// <summary>
    /// Bir temanın bütün değerleri (sihirbaz ve tema seçimi yazar). Renk takımı temanın varsayılan takımıdır: aynı
    /// kimlik ve aynı değerler, koyu palet de aynı.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ValuesOf(ThemeDefinition theme) => new Dictionary<string, string>
    {
        [ThemeCatalog.KeyThemeId] = theme.Id,
        [ThemeCatalog.KeyPaletteId] = ThemeCatalog.DefaultPaletteOf(theme).Id,
        [ThemeCatalog.KeyPrimary] = theme.Light.Primary,
        [ThemeCatalog.KeyAccent] = theme.Light.Accent,
        [ThemeCatalog.KeyBg] = theme.Light.Bg,
        [ThemeCatalog.KeySurface] = theme.Light.Surface,
        [ThemeCatalog.KeyText] = theme.Light.Text,
        [ThemeCatalog.KeyMuted] = theme.Light.Muted,
        [ThemeCatalog.KeyBorder] = theme.Light.Border,
        [ThemeCatalog.KeyFontHeading] = theme.HeadingFont,
        [ThemeCatalog.KeyFontBody] = theme.BodyFont,
        [ThemeCatalog.KeyButtonRadius] = Px(theme.ButtonRadius),
        [ThemeCatalog.KeyCardRadius] = Px(theme.CardRadius),
        [ThemeCatalog.KeyMode] = theme.DefaultMode,
        [ThemeCatalog.KeyLayoutHeader] = theme.Layout.Header,
        [ThemeCatalog.KeyLayoutHero] = theme.Layout.Hero,
        [ThemeCatalog.KeyLayoutHomeRooms] = theme.Layout.HomeRooms,
        [ThemeCatalog.KeyLayoutRoomList] = theme.Layout.RoomList,
    };

    /// <summary>Bir renk takımının yazdığı değerler: takım kimliği, 7 renk ve takımın varsayılan modu.</summary>
    public static IReadOnlyDictionary<string, string> ValuesOf(ColorPalette palette) => new Dictionary<string, string>
    {
        [ThemeCatalog.KeyPaletteId] = palette.Id,
        [ThemeCatalog.KeyPrimary] = palette.Light.Primary,
        [ThemeCatalog.KeyAccent] = palette.Light.Accent,
        [ThemeCatalog.KeyBg] = palette.Light.Bg,
        [ThemeCatalog.KeySurface] = palette.Light.Surface,
        [ThemeCatalog.KeyText] = palette.Light.Text,
        [ThemeCatalog.KeyMuted] = palette.Light.Muted,
        [ThemeCatalog.KeyBorder] = palette.Light.Border,
        [ThemeCatalog.KeyMode] = palette.DefaultMode,
    };
}
