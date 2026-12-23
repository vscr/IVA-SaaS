namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Platform konsolu görünüm yardımcıları: otel/kullanıcı baş harfleri ve sabit avatar rengi.</summary>
public static class PlatformUi
{
    public static string Initials(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "?";
        var source = text.Contains('@') ? text[..text.IndexOf('@')] : text;
        var parts = source.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "?";
        var initials = parts.Length == 1
            ? parts[0][..Math.Min(2, parts[0].Length)]
            : string.Concat(parts[0][0], parts[1][0]);
        return initials.ToUpper(new System.Globalization.CultureInfo("tr-TR"));
    }

    /// <summary>Aynı anahtar her zaman aynı renk sınıfını alır (c0…c5).</summary>
    public static string ColorClass(string? key)
    {
        var hash = 0;
        foreach (var ch in key ?? "") hash = unchecked(hash * 31 + ch);
        return "c" + (Math.Abs(hash % 6));
    }

    private static readonly System.Globalization.CultureInfo Tr = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Gün yazıyla: "1 Ocak 2027, Cuma" (wwwroot/js/license-dates.js formatLong ile aynı).</summary>
    public static string LongDate(DateOnly day) => day.ToString("d MMMM yyyy, dddd", Tr);

    /// <summary>UTC kayıt zamanını otelin saat dilimine çevirir (geçersiz dilimde platform varsayılanı).</summary>
    public static DateTime HotelTime(DateTime utc, string? timeZoneId) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc),
            IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantTimeZone.Resolve(timeZoneId));

    /// <summary>Yüzde, CSS için noktalı (kültürden bağımsız).</summary>
    public static string Percent(double value) => Math.Clamp(value, 0, 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";
}
