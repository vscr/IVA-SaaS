namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafire gösterilen rezervasyon numarası. Önek otelin ayarından gelir; eski otellerde
/// ayar henüz yoksa mevcut #RES-00012 biçimi korunur.
/// </summary>
public static class ReservationCode
{
    public const string SettingKey = "reservation_code_prefix";
    public const string DefaultPrefix = "RES";

    public static string NormalizePrefix(string? prefix) => (prefix ?? string.Empty).Trim().Trim('-').Trim();

    public static string Format(int reservationId) => Format(DefaultPrefix, reservationId);

    public static string Format(string? prefix, int reservationId)
    {
        var value = NormalizePrefix(prefix);
        return value.Length == 0 ? $"#{reservationId:D5}" : $"#{value}-{reservationId:D5}";
    }

    public static string FromSettings(IReadOnlyDictionary<string, string?> settings, int reservationId) =>
        Format(settings.TryGetValue(SettingKey, out var value) ? value : DefaultPrefix, reservationId);

    /// <summary>
    /// Misafirin yazdığı numarayı kimliğe çevirir: <c>#RES-00012</c>, <c>RES-12</c>, <c>00012</c> ve <c>12</c> aynı
    /// rezervasyondur; sondaki rakamlar esas alınır. Arapça klavyedeki rakamlar (١٢) da kabul edilir.
    /// Takip sorgusu ayrıca e-posta/telefon eşleşmesi ister.
    /// </summary>
    public static bool TryParse(string? input, out int reservationId)
    {
        reservationId = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;

        var text = input.Trim();
        var start = text.Length;
        while (start > 0 && char.IsDigit(text[start - 1])) start--;
        if (start == text.Length) return false;

        long value = 0;
        for (var i = start; i < text.Length; i++)
        {
            value = value * 10 + (long)char.GetNumericValue(text[i]);
            if (value > int.MaxValue) return false;
        }

        reservationId = (int)value;
        return reservationId > 0;
    }
}
