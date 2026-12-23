namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Panel iptal penceresinin, rezervasyonda dondurulan koşula göre iade önerisi. Tazminat tutarı hesaplanmaz
/// (<see cref="CancellationPolicyResolver"/>: kesinti otelin kararı); yalnız koşulun açıkça söylediği iki durum ayrılır:
/// iade edilmez plan (iade yok) ve ücretsiz iptal süresi (tam iade). Süre geçtiyse karar otelde kalır.
/// </summary>
public enum CancellationRefundAdvice
{
    /// <summary>Panelden ya da kanaldan girilmiş: kayıtlı koşul yok.</summary>
    NotRecorded,
    /// <summary>Ücretsiz iptal son günü (dahil) geçmedi: ödenenin tamamı iade edilir.</summary>
    FreeCancellation,
    /// <summary>Ücretsiz iptal süresi doldu: kesinti otelin kararı, tam iade önerilmez.</summary>
    AfterFreeCancellation,
    /// <summary>İade edilmez plan: koşula göre iade yok.</summary>
    NonRefundable
}

public static class CancellationRefundAdvices
{
    public static CancellationRefundAdvice Resolve(bool nonRefundable, DateTime? freeCancellationUntil, DateTime hotelToday)
    {
        if (nonRefundable) return CancellationRefundAdvice.NonRefundable;
        if (freeCancellationUntil is not DateTime until) return CancellationRefundAdvice.NotRecorded;
        return hotelToday.Date <= until.Date
            ? CancellationRefundAdvice.FreeCancellation
            : CancellationRefundAdvice.AfterFreeCancellation;
    }
}

/// <summary>
/// Panel iptal penceresinin ilk satırı (fiyat uçtan uca testi H3, 24.11.2026): rezervasyonda dondurulan koşulu hatırlatır.
/// Yalnız kayıtlı alanlar (iade edilmez, son ücretsiz iptal günü, ön ödeme tutarı) okunur; hesap yapılmaz, iptal ve iade
/// davranışı değişmez. Koşul kaydı olmayan (panel/kanal) rezervasyonda null.
/// </summary>
public static class CancellationTermsReminder
{
    private static readonly System.Globalization.CultureInfo Turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    public static string? Panel(bool nonRefundable, DateTime? freeCancellationUntil, decimal prepaymentAmount, DateTime hotelToday)
    {
        var prepayment = prepaymentAmount > 0 ? "₺" + MoneyFormat.N2(prepaymentAmount) : null;
        var date = freeCancellationUntil?.ToString("d MMMM yyyy", Turkish);
        return CancellationRefundAdvices.Resolve(nonRefundable, freeCancellationUntil, hotelToday) switch
        {
            CancellationRefundAdvice.NonRefundable =>
                "Bu rezervasyon iade edilmez: ücretsiz iptal yok" + (prepayment == null ? "." : ", ön ödeme " + prepayment + "."),
            CancellationRefundAdvice.FreeCancellation =>
                $"Ücretsiz iptal {date} tarihine kadar; bugün iptal ücretsiz." + (prepayment == null ? "" : " Ön ödeme " + prepayment + "."),
            CancellationRefundAdvice.AfterFreeCancellation =>
                $"Ücretsiz iptal süresi geçti (son gün {date})." + (prepayment == null ? "" : " Ön ödeme " + prepayment + "."),
            _ => null
        };
    }
}
