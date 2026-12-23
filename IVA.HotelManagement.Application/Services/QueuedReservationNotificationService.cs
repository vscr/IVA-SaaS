using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Misafir/otel e-postası paneldeki ya da misafir sitesindeki isteği bekletmez (14.11.2026). SMTP'ye ulaşılamayınca
/// (sağlayıcı giden portu düşürüyor) her gönderim ~20 sn sürer; bir bildirim misafire ve birkaç yöneticiye gittiği için
/// istek proxy zaman aşımını (~30 sn, HTTP 504) geçiyordu.
///
/// Yeni rezervasyon, grup ve durum değişikliği bildirimleri bu yüzden isteğin kendi otelinin outbox'ına yazılır
/// (<see cref="NotificationOutboxService"/>; TenantId DbContext'te damgalanır). <see cref="NotificationOutboxWorker"/>
/// her oteli kendi tenant kapsamında işler: aynı bildiriciyi çağırır, hata olursa geri çekilerek yeniden dener.
/// Outbox teslimatı sırasında (<see cref="NotificationDeliveryContext.IsOutboxDelivery"/>) ve diğer bildirimlerde asıl
/// bildirici doğrudan çalışır. Kuyruğa yazılamazsa (ör. tenant bağlamı yok) bildirim eskisi gibi doğrudan gönderilir.
/// Otelin e-postası kapalıysa (IEmailService.IsEnabledAsync) kuyruğa satır yazılmaz.
/// </summary>
public sealed class QueuedReservationNotificationService(
    ReservationNotificationService inner,
    NotificationOutboxService outbox,
    NotificationDeliveryContext delivery,
    ApplicationDbContext db,
    IEmailService email,
    ILogger<QueuedReservationNotificationService> logger) : IReservationNotificationService
{
    public Task NotifyNewReservationAsync(int reservationId, string? guestLang = null, bool isUpdate = false) =>
        delivery.IsOutboxDelivery
            ? inner.NotifyNewReservationAsync(reservationId, guestLang, isUpdate)
            : QueueOrSendAsync(NotificationOutboxKind.NewReservation, $"new:{reservationId}",
                new NewReservationPayload(reservationId, guestLang, isUpdate),
                () => inner.NotifyNewReservationAsync(reservationId, guestLang, isUpdate));

    public Task NotifyGroupReservationAsync(List<int> reservationIds, string? guestLang = null, bool isUpdate = false) =>
        delivery.IsOutboxDelivery || reservationIds.Count == 0
            ? inner.NotifyGroupReservationAsync(reservationIds, guestLang, isUpdate)
            : QueueOrSendAsync(NotificationOutboxKind.GroupReservation, $"group:{reservationIds[0]}",
                new GroupReservationPayload(reservationIds.ToList(), guestLang, isUpdate),
                () => inner.NotifyGroupReservationAsync(reservationIds, guestLang, isUpdate));

    public Task NotifyStatusChangedAsync(int reservationId, string oldStatus, string newStatus, string? guestLang = null) =>
        delivery.IsOutboxDelivery
            ? inner.NotifyStatusChangedAsync(reservationId, oldStatus, newStatus, guestLang)
            : QueueOrSendAsync(NotificationOutboxKind.StatusChanged, $"status:{reservationId}:{newStatus}",
                new StatusChangedPayload(reservationId, oldStatus, newStatus, guestLang),
                () => inner.NotifyStatusChangedAsync(reservationId, oldStatus, newStatus, guestLang));

    public Task NotifyAgencyCancellationAsync(int reservationId) =>
        delivery.IsOutboxDelivery
            ? inner.NotifyAgencyCancellationAsync(reservationId)
            : QueueOrSendAsync(NotificationOutboxKind.AgencyCancellation, $"agency-cancel:{reservationId}",
                new AgencyCancellationPayload(reservationId), () => inner.NotifyAgencyCancellationAsync(reservationId));

    public Task SendCheckInRemindersAsync() => inner.SendCheckInRemindersAsync();

    public Task NotifyICalReservationAsync(int reservationId, string source, bool isCancelled) =>
        inner.NotifyICalReservationAsync(reservationId, source, isCancelled);

    public Task NotifyBookingBlockedDateAsync(string roomCode, string roomName, DateTime checkIn, DateTime checkOut, string addReservationUrl) =>
        inner.NotifyBookingBlockedDateAsync(roomCode, roomName, checkIn, checkOut, addReservationUrl);

    public Task SendAgencyReservationNotificationAsync(string adminEmail, string agencyName, string roomName, DateTime checkIn,
        DateTime checkOut, string guestName, int guestCount, bool breakfastIncluded, int reservationId, bool autoConfirmed = false) =>
        inner.SendAgencyReservationNotificationAsync(adminEmail, agencyName, roomName, checkIn, checkOut, guestName, guestCount,
            breakfastIncluded, reservationId, autoConfirmed);

    // Her olay ayrı satırdır (aynı geçiş tekrar yaşanabilir: iptal → yeniden etkinleştir → iptal); anahtar bu yüzden
    // benzersiz son ek taşır. Anahtarda yalnız kimlik ve durum adı var; misafir verisi yok.
    private async Task QueueOrSendAsync(NotificationOutboxKind kind, string key, object payload, Func<Task> sendNow)
    {
        // SMTP'si kapalı ya da eksik otel: gönderilecek bir şey yok, kuyruğa satır yazılmaz (SMTP'siz otelde kuyruk boş
        // kalır). Asıl bildirici bu durumda bağlanmadan hemen döner; eski davranış aynen korunur.
        // Ayar okunamazsa (ör. parola çözülemiyor) kuyruğa yazılır; outbox teslimatı bunu yeniden denenecek arıza sayar.
        bool enabled;
        try { enabled = await email.IsEnabledAsync(); }
        catch (Exception) { enabled = true; }
        if (!enabled)
        {
            await sendNow();
            return;
        }
        try
        {
            await outbox.EnqueueAndSaveAsync(kind, $"{key}:{Guid.NewGuid():N}", payload, CancellationToken.None);
            return;
        }
        catch (Exception ex)
        {
            // Yazılamayan satır isteğin sonraki kayıtlarına karışmasın.
            foreach (var entry in db.ChangeTracker.Entries<NotificationOutbox>().Where(e => e.State == EntityState.Added).ToList())
                entry.State = EntityState.Detached;
            logger.LogError("Bildirim kuyruğa yazılamadı ({Kind}, {ErrorType}); doğrudan gönderiliyor.", kind, ex.GetType().Name);
        }
        await sendNow();
    }
}
