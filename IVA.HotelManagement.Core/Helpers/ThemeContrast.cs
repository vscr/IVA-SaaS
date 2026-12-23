using System.Globalization;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Tema renkleri için saf kontrast hesabı (WCAG 2.2, sRGB bağıl parlaklık). Sunucu, panel ve testler aynı formülü
/// kullanır; panelin JS kopyası <c>wwwroot/js/theme-contrast.js</c>, eşitliği testle sabit.
/// </summary>
public static partial class ThemeContrast
{
    /// <summary>Normal metin için AA eşiği.</summary>
    public const double Minimum = 4.5;

    /// <summary>Düğme yazısının iki adayı: beyaz ve koyu mürekkep.</summary>
    public const string White = "#FFFFFF";
    public const string Ink = "#141414";

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexPattern();

    /// <summary><c>#RRGGBB</c> biçimi mi (yalnız bu biçim kaydedilir ve basılır).</summary>
    public static bool IsHex(string? value) => value != null && HexPattern().IsMatch(value);

    /// <summary>Okumada hoşgörü: <c>#RGB</c> ve küçük harf <c>#RRGGBB</c>'ye çevrilir; geçersizse null.</summary>
    public static string? Normalize(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        if (v.Length == 4 && v[0] == '#' && v.Skip(1).All(Uri.IsHexDigit))
            v = $"#{v[1]}{v[1]}{v[2]}{v[2]}{v[3]}{v[3]}";
        return IsHex(v) ? v.ToUpperInvariant() : null;
    }

    private static (int R, int G, int B) Rgb(string hex)
    {
        var h = Normalize(hex) ?? throw new ArgumentException($"Geçersiz renk: {hex}", nameof(hex));
        return (int.Parse(h.AsSpan(1, 2), NumberStyles.HexNumber),
                int.Parse(h.AsSpan(3, 2), NumberStyles.HexNumber),
                int.Parse(h.AsSpan(5, 2), NumberStyles.HexNumber));
    }

    private static double Channel(int c)
    {
        var s = c / 255.0;
        return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
    }

    /// <summary>sRGB bağıl parlaklık (0 = siyah, 1 = beyaz).</summary>
    public static double Luminance(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return 0.2126 * Channel(r) + 0.7152 * Channel(g) + 0.0722 * Channel(b);
    }

    /// <summary>İki renk arasındaki kontrast oranı (1–21).</summary>
    public static double Ratio(string a, string b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>Zemindeki düğme yazısı: beyaz ile koyu mürekkepten kontrastı yüksek olan (eşitlikte beyaz).</summary>
    public static string InkFor(string background) =>
        Ratio(White, background) >= Ratio(Ink, background) ? White : Ink;

    /// <summary>
    /// "Önerilen değer": rengi aynı tonda (HSL'de yalnız açıklık değişir) zemine göre koyulaştırıp ya da açıp eşiği
    /// geçen ilk değer. Renk zaten eşiği geçiyorsa kendisi döner.
    /// </summary>
    public static string Suggest(string color, string against, double minimum = Minimum)
    {
        var c = Normalize(color) ?? throw new ArgumentException($"Geçersiz renk: {color}", nameof(color));
        if (Ratio(c, against) >= minimum) return c;

        var (h, s, l) = ToHsl(Rgb(c));
        // Açık zeminde koyulaştır, koyu zeminde aç. Seçilen yönde eşik tutmazsa (orta ton zemin) öbür yön denenir.
        var darken = Luminance(against) > 0.18;
        foreach (var dir in new[] { darken ? -1 : 1, darken ? 1 : -1 })
        {
            for (var step = 1; step <= 100; step++)
            {
                var nl = Math.Clamp(l + dir * step / 100.0, 0, 1);
                var candidate = FromHsl(h, s, nl);
                if (Ratio(candidate, against) >= minimum) return candidate;
                if (nl is 0 or 1) break;
            }
        }
        return InkFor(against);
    }

    private static (double H, double S, double L) ToHsl((int R, int G, int B) rgb)
    {
        double r = rgb.R / 255.0, g = rgb.G / 255.0, b = rgb.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        if (max == min) return (0, 0, l);
        var d = max - min;
        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h;
        if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
        else if (max == g) h = (b - r) / d + 2;
        else h = (r - g) / d + 4;
        return (h / 6, s, l);
    }

    private static string FromHsl(double h, double s, double l)
    {
        double r, g, b;
        if (s == 0) r = g = b = l;
        else
        {
            var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
            var p = 2 * l - q;
            r = Hue(p, q, h + 1.0 / 3);
            g = Hue(p, q, h);
            b = Hue(p, q, h - 1.0 / 3);
        }
        return $"#{To255(r):X2}{To255(g):X2}{To255(b):X2}";

        static int To255(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 255, MidpointRounding.AwayFromZero);
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6) return p + (q - p) * 6 * t;
            if (t < 1.0 / 2) return q;
            if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
            return p;
        }
    }
}
