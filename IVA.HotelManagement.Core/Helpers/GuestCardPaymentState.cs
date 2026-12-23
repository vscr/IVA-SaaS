namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafirin onay sayfasında ve panelde kartla ödemenin durumu (Heritage GuestCardPaymentState, 09.10.2026 satış 5b).
/// Kart seçilip ödeme alınamadığında (3D doğrulama kodu hatalı, banka reddi, sayfa terk edildi) durum tek seferlik
/// mesajdan değil ödeme kayıtlarından okunur; yenilemede kaybolmaz.
/// </summary>
public enum GuestCardPaymentState
{
    /// <summary>İncelenen kart işlemi yok ve bekleyen kart tahsilatı gerekmiyor: özel durum yok.</summary>
    None,
    /// <summary>Kartla ödeme seçildi, henüz denenmedi ya da oturum yarıda bırakıldı.</summary>
    Awaiting,
    /// <summary>Son deneme sağlayıcı/banka tarafından reddedildi.</summary>
    Failed,
    /// <summary>Sonucu bekleyen ödeme var (incelemede); misafir yeniden ödememeli.</summary>
    Checking
}

public static class GuestCardPaymentStates
{
    // Hedefin ödeme durumları: Pending (oturum açık), Failed, Success (iadeler RefundStatus'ta), ReviewRequired.
    private static readonly string[] Collected = { "Success" };
    // İade sürerken ya da sonucu bilinmezken (satış 5c) tahsilat askıda: misafir yeniden ödememeli.
    private static readonly string[] InFlight = { "ReviewRequired", "Refunding", "RefundUnknown" };

    /// <param name="paymentStatusesNewestFirst">Rezervasyonun (grupta tüm odaların) ödeme kayıt durumları, en yenisi önce.</param>
    public static GuestCardPaymentState Resolve(
        string paymentMethod, string reservationStatus, decimal paidTotal, IReadOnlyList<string> paymentStatusesNewestFirst)
    {
        // İptalden sonra gelen tahsilat da incelemede kalır; misafir yenilemede bu durumu görmelidir.
        if (paymentStatusesNewestFirst.Any(s => InFlight.Contains(s)))
            return GuestCardPaymentState.Checking;

        if (paymentMethod != "CreditCard" || reservationStatus != "Pending" || paidTotal > 0)
            return GuestCardPaymentState.None;

        if (paymentStatusesNewestFirst.Any(s => Collected.Contains(s)))
            return GuestCardPaymentState.None;

        return paymentStatusesNewestFirst.Count > 0 && paymentStatusesNewestFirst[0] == "Failed"
            ? GuestCardPaymentState.Failed
            : GuestCardPaymentState.Awaiting;
    }
}
