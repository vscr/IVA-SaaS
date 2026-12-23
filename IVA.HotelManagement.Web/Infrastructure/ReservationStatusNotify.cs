using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Paneldeki tek rezervasyon durum değişikliğinden sonra misafire durum e-postası
/// (<see cref="IReservationNotificationService.NotifyStatusChangedAsync"/>). Rezervasyon listesi/detayı
/// (ReservationManagementController.UpdateStatus) ve Doluluk Takvimi'nin günlük durum listesi
/// (CalendarController.UpdateDailyStatus) aynı yolu kullanır. Gönderim koşulları (e-posta açık, misafir e-postası var,
/// iptalde "notify_cancellation" ayarı) serviste denetlenir. Bildirim hatası durum kaydını bozmaz: yalnız loglanır.
/// Uygulamada e-posta istekte gönderilmez; QueuedReservationNotificationService otelin outbox'ına yazar.
/// </summary>
public static class ReservationStatusNotify
{
    public static async Task AfterStatusChangeAsync(IReservationNotificationService? notifications, int reservationId,
        string oldStatus, ReservationStatus newStatus)
    {
        if (notifications == null) return;
        // Gelmedi ve geri alma otel içi karardır; misafire kendiliğinden e-posta gönderilmez.
        if (newStatus == ReservationStatus.NoShow || oldStatus == nameof(ReservationStatus.NoShow)) return;
        try
        {
            await notifications.NotifyStatusChangedAsync(reservationId, oldStatus, newStatus.ToString());
        }
        catch (Exception)
        {
            Serilog.Log.Error("Reservation notification failed.");
        }
    }
}
