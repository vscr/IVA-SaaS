namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// ExchangeRate-API anahtarı (docs/EXCHANGE_RATES_PLATFORM.md): otel bazlı; platform yöneticisi otel detayından girer.
/// Biçim denetimi yalnız bariz hataları yakalar (sağlayıcının anahtarı 24 karakterlik onaltılıktır; ileride değişebilir diye
/// 8–64 harf/rakam/tire kabul edilir). Anahtar hiçbir ekrana, günlüğe ya da adrese yazılmaz; ekranda yalnız son 4 karakter.
/// </summary>
public static class ExchangeRateApiKey
{
    public const int MaxLength = 64;

    /// <summary>Otelin tek seçimi: misafir sitesinde yaklaşık döviz karşılığı gösterilsin mi ("true"/"false").</summary>
    public const string GuestDisplaySettingKey = "guest_exchange_rates_enabled";

    /// <summary>
    /// Eski (16.11.2026 öncesi) otel panelinden girilmiş düz metin ayar anahtarı: şifreli anahtar girilene kadar yalnız misafir
    /// gösterimi için eskisi gibi okunur; platform şifreli anahtarı kaydedince silinir.
    /// </summary>
    public const string LegacyTenantSettingKey = "exchange_rate_api_key";

    public static string? Normalize(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>Geçersizse Türkçe hata; geçerliyse null. Hata metni anahtarı içermez.</summary>
    public static string? Validate(string? value)
    {
        var key = Normalize(value);
        if (key == null) return "API anahtarını yazın.";
        if (key.Length is < 8 or > MaxLength || !key.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return "Bu bir ExchangeRate-API anahtarına benzemiyor. Anahtarı ExchangeRate-API panelinden (Dashboard → API Key) kopyalayın.";
        return null;
    }

    /// <summary>Ekranda gösterilecek son 4 karakter.</summary>
    public static string? Ending(string? key) => string.IsNullOrEmpty(key) ? null : key.Length <= 4 ? key : key[^4..];
}
