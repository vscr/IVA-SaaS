namespace IVA.HotelManagement.Core.Interfaces;

public interface IReservationNotificationService
{
    /// <summary>Yeni rezervasyon: misafire onay + admin'e bildirim</summary>
    Task NotifyNewReservationAsync(int reservationId, string? guestLang = null, bool isUpdate = false);

    /// <summary>Grup rezervasyonu: tüm odalar için tek mail (misafir + admin)</summary>
    Task NotifyGroupReservationAsync(List<int> reservationIds, string? guestLang = null, bool isUpdate = false);

    /// <summary>Durum değişikliği: misafire bildirim</summary>
    Task NotifyStatusChangedAsync(int reservationId, string oldStatus, string newStatus, string? guestLang = null);

    /// <summary>Acente iptali: yalnız otelin yöneticilerine bildirim.</summary>
    Task NotifyAgencyCancellationAsync(int reservationId);

    /// <summary>Check-in hatırlatma (background service)</summary>
    Task SendCheckInRemindersAsync();

    /// <summary>iCal sync: Airbnb/Booking yeni veya iptal rezervasyon — sadece admin'e bildirim</summary>
    Task NotifyICalReservationAsync(int reservationId, string source, bool isCancelled);

    /// <summary>Booking iCal senkronu yeni bir tarih aralığını blokladığında admin'e "rezervasyon ekle" linki içeren bildirim</summary>
    Task NotifyBookingBlockedDateAsync(string roomCode, string roomName, DateTime checkIn, DateTime checkOut, string addReservationUrl);

    Task SendAgencyReservationNotificationAsync(
    string adminEmail,
    string agencyName,
    string roomName,
    DateTime checkIn,
    DateTime checkOut,
    string guestName,
    int guestCount,
    bool breakfastIncluded,
    int reservationId, bool autoConfirmed = false);
}