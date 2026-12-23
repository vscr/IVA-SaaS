namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Misafir telefonundan wa.me sohbet bağlantısı (Bugün sayfasının günlük durum kartı). Kural rezervasyon detayındakiyle
/// aynı: yalnız rakamlar; "00" uluslararası öneki atılır; 0 ile başlayan 11 haneli Türkiye numarasına 90 eklenir.
/// Mesaj metni eklenmez (takvimdeki günlük listede de yalnız sohbet açılıyordu).
/// </summary>
public static class WhatsAppLink
{
    /// <summary>wa.me numarası; numara kayıtlı değilse ya da çok kısaysa boş.</summary>
    public static string Number(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return "";
        var digits = new string(phone.Where(char.IsDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) digits = digits[2..];
        else if (digits.StartsWith('0') && digits.Length == 11) digits = "90" + digits[1..];
        return digits.Length >= 10 ? digits : "";
    }

    /// <summary>https://wa.me/… adresi; numara yoksa null.</summary>
    public static string? Url(string? phone) => Number(phone) is { Length: > 0 } number ? "https://wa.me/" + number : null;
}
