namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafir sitesindeki tanıtım (demo) şeridi (docs/GUEST_ROOM_CARDS.md §5). Ayar mevcut SiteSettings tablosunda durur:
/// <see cref="EnabledKey"/> "1" iken açık, boş / eksikken kapalı; isteğe bağlı metin dil başına
/// <c>site_demo_notice_text_{dil}</c>. Bu anahtarları yalnız platform yöneticisi yazar (Platform → otel detayı);
/// otel paneli yazamaz (SiteSettingService.SetValueAsync reddeder).
/// </summary>
public static class SiteDemoNotice
{
    public const string EnabledKey = "site_demo_notice";
    public const string TextKeyPrefix = "site_demo_notice_text_";
    public const int MaxTextLength = 300;

    /// <summary>Platformun metin alanı açtığı diller (seed dilleri).</summary>
    public static IReadOnlyList<string> Languages { get; } = ["tr", "en", "ar"];

    public static string TextKey(string lang) => TextKeyPrefix + lang;

    /// <summary>Otel panelinin yazamayacağı anahtar mı (büyük/küçük harf duyarsız).</summary>
    public static bool IsPlatformKey(string? key) =>
        key != null && (key.Equals(EnabledKey, StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith(TextKeyPrefix, StringComparison.OrdinalIgnoreCase));

    public static bool IsOn(IReadOnlyDictionary<string, string?> settings) =>
        settings.TryGetValue(EnabledKey, out var value) && value?.Trim() == "1";

    public static string DefaultText(string? lang) => lang switch
    {
        "en" => "This is a demo website. Bookings are not real and no payment is taken.",
        "ar" => "هذا موقع تجريبي. الحجوزات ليست حقيقية ولا يتم تحصيل أي مبلغ.",
        _ => "Bu bir tanıtım sitesidir. Rezervasyonlar gerçek değildir, ödeme alınmaz."
    };

    /// <summary>Gösterilecek metin: o dilin özel metni, yoksa o dilin varsayılanı (seed dışı dilde İngilizce).</summary>
    public static string Text(IReadOnlyDictionary<string, string?> settings, string? lang)
    {
        lang = string.IsNullOrWhiteSpace(lang) ? "tr" : lang.Trim().ToLowerInvariant();
        return settings.TryGetValue(TextKey(lang), out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom.Trim()
            : DefaultText(Languages.Contains(lang) ? lang : "en");
    }

    /// <summary>Platform formundan gelen metin: kırpılır, boşsa null (varsayılan metin), uzunsa hata.</summary>
    public static string? NormalizeText(string? submitted)
    {
        var text = submitted?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > MaxTextLength)
            throw new ArgumentException($"Şerit metni en çok {MaxTextLength} karakter olabilir.");
        return text;
    }
}
