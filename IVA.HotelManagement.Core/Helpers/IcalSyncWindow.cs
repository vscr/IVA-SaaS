namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// iCal senkronizasyon limiti (16.11.2026): bugünden kaç ay ileriye kadar bütün iCal bağlantılarının (Airbnb, Booking.com,
/// Hotels.com) işleneceği. Eskiden kanal başına iki ayardı (<see cref="LegacyKeys"/>); artık tek genel ayar
/// (<see cref="SettingKey"/>). Migration yok: genel ayar yoksa eski değerlerin en genişi kullanılır, böylece hiçbir kanal
/// daha önce aldığı ileri tarihli kapanışları kaybetmez (dar pencere uzak tarihleri senkron dışı bırakıp çift satışa yol
/// açabilirdi). Kayıt yalnız genel ayarı yazar; eski anahtarlar bundan sonra okunmaz (genel ayar varken).
/// </summary>
public static class IcalSyncWindow
{
    public const string SettingKey = "ical_sync_months";
    public static readonly string[] LegacyKeys = ["ical_airbnb_sync_months", "ical_booking_sync_months"];
    public const int Default = 6;
    public const int Min = 1;
    public const int Max = 24;

    public static int Clamp(int months) => Math.Clamp(months, Min, Max);

    /// <summary>Etkin ay sayısı: genel ayar; yoksa eski kanal ayarlarının en genişi; o da yoksa <see cref="Default"/>.</summary>
    public static int FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        if (TryParse(settings.GetValueOrDefault(SettingKey), out var general)) return Clamp(general);
        var legacy = LegacyKeys.Select(k => TryParse(settings.GetValueOrDefault(k), out var v) ? v : (int?)null)
            .Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return legacy.Count > 0 ? Clamp(legacy.Max()) : Default;
    }

    private static bool TryParse(string? value, out int months) =>
        int.TryParse(value?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out months);
}
