using System.Globalization;
using System.Text.RegularExpressions;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Otel bazlı Google Vision API anahtarı (docs/PASSPORT_OCR_VISION.md): biçim denetimi, ekranda yalnız son 4 karakter ve aylık
/// okuma sayacının site ayarı anahtarı. Anahtarın kendisi hiçbir zaman ekrana, günlüğe ya da adres satırına yazılmaz.
/// </summary>
public static partial class VisionApiKey
{
    public const int MinLength = 20;
    public const int MaxLength = 200;

    /// <summary>Aylık başarılı okuma sayısı (SiteSettings, otel bazlı). Otel panelinden yazılamaz (SiteSettingService reddeder).</summary>
    public const string UsageKeyPrefix = "ocr_usage_";

    public static string UsageKey(DateTime utc) => UsageKeyPrefix + utc.ToString("yyyyMM", CultureInfo.InvariantCulture);

    public static bool IsUsageKey(string? key) =>
        key != null && key.StartsWith(UsageKeyPrefix, StringComparison.OrdinalIgnoreCase);

    public static string? Normalize(string? key) => string.IsNullOrWhiteSpace(key) ? null : key.Trim();

    /// <summary>Hata metni ya da geçerliyse null. Google API anahtarları harf, rakam, '-' ve '_' içerir (genelde "AIza" ile başlar).</summary>
    public static string? Validate(string? key)
    {
        key = Normalize(key);
        if (key == null) return "API anahtarını girin.";
        if (key.Length < MinLength || key.Length > MaxLength || !KeyPattern().IsMatch(key))
            return "Bu bir Google API anahtarına benzemiyor. Google Cloud Console'daki anahtarı boşluksuz kopyalayın.";
        return null;
    }

    /// <summary>Ekranda gösterilecek tek parça: son 4 karakter (kısa değerde hiçbir şey).</summary>
    public static string? Ending(string? key) => key is { Length: >= 8 } ? key[^4..] : null;

    public static string Masked(string? key) => Ending(key) is { } end ? "••••" + end : "••••";

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex KeyPattern();
}
