namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Rezervasyon formunun yanındaki bilgilendirme notları (<c>reservation_info_{dil}</c>), W-03.
/// Panel eskiden boş alanı sabit bir metinle doldururdu (giriş 14:00, çıkış 12:00, "48 saat ücretsiz iptal", kahvaltı dahil).
/// Bu metin otelin gerçek ayarlarıyla çelişebildiği için artık varsayılan yoktur; o metin aynen kayıtlıysa da otelin yazdığı not
/// sayılmaz ve misafire gösterilmez. Otelin kendi yazdığı notlara dokunulmaz. Saat ve iptal koşulu misafire ayarlardan
/// üretilerek gösterilir (rezervasyon sihirbazının koşul kutusu ve e-posta).
/// </summary>
public static class ReservationInfoNotes
{
    public static string SettingKey(string languageCode) => $"reservation_info_{languageCode}";

    /// <summary>Panelin eski sabit varsayılanları (dil koduna göre).</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyDefaults = new Dictionary<string, string>
    {
        ["tr"] = "Rezervasyonunuz onay sonrası kesinleşir.\nGiriş saati: 14:00, Çıkış saati: 12:00\nÜcretsiz iptal: 48 saat öncesine kadar.\nKahvaltı tüm odalarımızda dahildir.",
        ["en"] = "Your reservation is confirmed after approval.\nCheck-in: 14:00, Check-out: 12:00\nFree cancellation up to 48 hours before.\nBreakfast is included in all rooms.",
        ["ar"] = "يتم تأكيد حجزك بعد الموافقة.\nتسجيل الوصول: 14:00، المغادرة: 12:00\nإلغاء مجاني حتى 48 ساعة قبل الوصول.\nالإفطار مشمول في جميع الفيلات."
    };

    /// <summary>Eski sabit varsayılanlardan biri mi (satır sonu ve kenar boşluğu farkı gözetilmez).</summary>
    public static bool IsLegacyDefault(string? value)
    {
        var normalized = Normalize(value);
        return normalized.Length > 0 && LegacyDefaults.Values.Any(d => Normalize(d) == normalized);
    }

    /// <summary>Otelin yazdığı not; boşsa ya da eski sabit metinse <c>null</c>.</summary>
    public static string? Effective(string? value) =>
        string.IsNullOrWhiteSpace(value) || IsLegacyDefault(value) ? null : value.Trim();

    /// <summary>
    /// Misafire gösterilecek satırlar: dilin notu; o dil için hiç kayıt yoksa Türkçe not (önceki davranış). Dil için kayıt var
    /// ama boşsa ya da eski sabit metinse not gösterilmez.
    /// </summary>
    public static IReadOnlyList<string> Lines(IReadOnlyDictionary<string, string?> settings, string languageCode)
    {
        var own = settings.GetValueOrDefault(SettingKey(languageCode));
        var text = (own != null ? Effective(own) : Effective(settings.GetValueOrDefault(SettingKey("tr")))) ?? string.Empty;
        return text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    private static string Normalize(string? value) =>
        string.Join("\n", (value ?? string.Empty).Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
}
