using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Misafirin üyeliksiz rezervasyon takibi (Heritage <c>IReservationTrackingService</c>). SaaS farkı: erişim Heritage'daki
/// GUID takip kodu yerine misafir erişim belirteci (<c>Reservation.GuestAccessToken</c>, <c>?t=</c>) ile.
/// </summary>
public interface IReservationTrackingService
{
    /// <summary>Belirtece göre rezervasyonu getirir; bulunamazsa null.</summary>
    Task<ReservationTrackingDto?> GetByAccessTokenAsync(string? accessToken);

    /// <summary>
    /// Belirteci bilmeyen misafir için: rezervasyon no + e-posta veya telefon eşleşirse belirteci döner.
    /// Eşleşmezse null — hangi alanın yanlış olduğu bilinçli olarak söylenmez.
    /// </summary>
    Task<string?> FindAccessTokenAsync(int reservationId, string emailOrPhone);

    /// <summary>
    /// Misafirin iptal talebi. Ödeme alınmamış ve ödemesi sürmeyen beklemedeki rezervasyon (grupta tüm beklemedeki
    /// odalar) doğrudan iptal edilir ("cancelled_direct"); diğerlerinde talep kayda yazılır ve yöneticiye bildirilir
    /// ("cancel_requested"). Hata kodları: not_found, not_cancellable, already_requested, changed.
    /// </summary>
    Task<(bool Success, string ResultCode)> RequestCancellationAsync(string? accessToken, string? guestMessage);
}

/// <summary>Bildirim kuyruğu teslimatı: misafir iptali/iptal talebini yöneticilere e-postayla bildirir.</summary>
public interface IGuestCancellationNotifier
{
    Task NotifyAdminsAsync(int reservationId, bool alreadyCancelled);
}
