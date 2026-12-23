using System.Globalization;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Çok odalı (grup) rezervasyonda oda başına kısa iptal/ön ödeme satırı (fiyat uçtan uca testi H2, 24.11.2026).
/// Bir oda Standart, diğeri iade edilmez alındığında onay sayfası ve e-posta yalnız ilk odanın koşulunu yazıyordu.
/// Satır yalnız rezervasyonda DONDURULMUŞ alanlardan kurulur (iade edilmez, son ücretsiz iptal günü, ön ödeme tutarı);
/// yeniden hesap yapılmaz. Örnek: "Standart Oda · 201: 1 Şubat 2027 tarihine kadar ücretsiz iptal · ön ödeme ₺2.800",
/// "Standart Oda · 202: İade edilmez · ön ödeme ₺5.208".
/// </summary>
public static class RoomPolicySummary
{
    public readonly record struct Terms(bool NonRefundable, DateTime? FreeCancellationUntil, decimal PrepaymentAmount, string? PolicyText);

    /// <summary>Grupta odaların dondurulmuş koşulu birbirinden farklı mı (iade edilmez, son ücretsiz gün ya da koşul metni).</summary>
    public static bool Differ(IReadOnlyCollection<Terms> rooms) =>
        rooms.Count > 1 && rooms
            .Select(r => (r.NonRefundable, Until: r.FreeCancellationUntil?.Date, Text: (r.PolicyText ?? "").Replace("\r\n", "\n").Trim()))
            .Distinct().Count() > 1;

    /// <summary>Koşul kayıtlı mı (misafir sitesinden alınan oda); panelden girilen kayıtta satır yazılmaz.</summary>
    public static bool Recorded(Terms room) =>
        room.NonRefundable || room.FreeCancellationUntil.HasValue || !string.IsNullOrWhiteSpace(room.PolicyText);

    /// <summary>
    /// Kısa koşul: iade edilmez / "{tarih} tarihine kadar ücretsiz iptal" / "Ücretsiz iptal yok" ve ön ödeme varsa
    /// " · ön ödeme ₺X". translate anahtarın çevirisini döner; yoksa (null, boş, "[anahtar]") dile göre yedek metin.
    /// </summary>
    public static string Short(Terms room, Func<string, string?> translate, string lang, DateTime today)
    {
        var culture = DisplayCulture.For(lang);
        string condition;
        if (room.NonRefundable)
            condition = Text(translate, lang, "rateplan.non_refundable_badge", "İade edilmez", "Non-refundable", "غير قابل للاسترداد");
        else if (room.FreeCancellationUntil is DateTime until && until.Date >= today.Date)
            condition = Format(Text(translate, lang, "policy.room_free_until",
                "{0} tarihine kadar ücretsiz iptal", "Free cancellation until {0}", "إلغاء مجاني حتى {0}"),
                "{0} tarihine kadar ücretsiz iptal", until.ToString("d MMMM yyyy", culture));
        else
            condition = Text(translate, lang, "policy.room_no_free", "Ücretsiz iptal yok", "No free cancellation", "لا يوجد إلغاء مجاني");

        if (room.PrepaymentAmount <= 0) return condition;
        var symbol = Text(translate, lang, "common.currency_symbol", "₺", "₺", "₺");
        var prepayment = Format(Text(translate, lang, "policy.room_prepayment", "ön ödeme {0}", "prepayment {0}", "دفع مسبق {0}"),
            "ön ödeme {0}", symbol + MoneyFormat.Display(room.PrepaymentAmount));
        return condition + " · " + prepayment;
    }

    private static string Text(Func<string, string?> translate, string lang, string key, string tr, string en, string ar)
    {
        var value = translate(key);
        if (!string.IsNullOrWhiteSpace(value) && value != key && value != $"[{key}]") return value;
        return lang switch { "en" => en, "ar" => ar, _ => tr };
    }

    private static string Format(string template, string fallback, string arg)
    {
        try { return string.Format(CultureInfo.InvariantCulture, template, arg); }
        catch (FormatException) { return string.Format(CultureInfo.InvariantCulture, fallback, arg); }
    }
}
