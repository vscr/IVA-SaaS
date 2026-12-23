using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Notifications;

// Delivers due notifications for the current tenant scope with retry + exponential backoff.
// Runs inside a tenant scope (EF query filter limits rows to that tenant automatically).
public sealed class NotificationOutboxProcessor(
    ApplicationDbContext db,
    IReservationNotificationService notifier,
    NotificationDeliveryContext delivery,
    IContactMessageNotifier? contactNotifier = null,
    IGuestCancellationNotifier? cancellationNotifier = null,
    IChannexOutageNotifier? channexOutageNotifier = null, IChannelSupportNotifier? channelSupportNotifier = null)
{
    public const int MaxAttempts = 6;
    // Completed without sending (e.g. the hotel has no SMTP or admin address). Lets a later notice tell
    // "an email really left" apart from "nothing to send"; never set for the other kinds.
    public const string NotSent = "NotSent";
    private const int BatchSize = 20;

    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var due = await db.NotificationOutbox
            .Where(x => x.Status == NotificationOutboxStatus.Pending && x.AvailableAt <= now)
            .OrderBy(x => x.AvailableAt)
            .Take(BatchSize)
            .ToListAsync(ct);

        var delivered = 0;
        foreach (var item in due)
        {
            ct.ThrowIfCancellationRequested();
            item.ProcessingStartedAt = DateTime.UtcNow;
            item.AttemptCount++;
            try
            {
                delivery.IsOutboxDelivery = true;
                delivery.BusinessDate = item.Kind == NotificationOutboxKind.CheckInReminders
                    ? ReadBusinessDate(item) : null;
                var sent = await DeliverAsync(item);
                item.Status = NotificationOutboxStatus.Completed;
                item.CompletedAt = DateTime.UtcNow;
                item.LastError = sent ? null : NotSent;
                delivered++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never persist provider/message bodies; keep only a short reason.
                item.LastError = ex.GetType().Name;
                if (item.AttemptCount >= MaxAttempts)
                    item.Status = NotificationOutboxStatus.Failed;
                else
                    item.AvailableAt = DateTime.UtcNow.Add(Backoff(item.AttemptCount));
            }
            finally
            {
                delivery.IsOutboxDelivery = false;
                delivery.BusinessDate = null;
            }
            await db.SaveChangesAsync(ct);
        }
        return delivered;
    }

    // False only when a notifier reports that it completed without sending anything.
    private async Task<bool> DeliverAsync(NotificationOutbox item)
    {
        switch (item.Kind)
        {
            case NotificationOutboxKind.NewReservation:
                var single = Deserialize<NewReservationPayload>(item);
                await notifier.NotifyNewReservationAsync(single.ReservationId, single.GuestLang, single.IsUpdate);
                break;
            case NotificationOutboxKind.GroupReservation:
                var group = Deserialize<GroupReservationPayload>(item);
                await notifier.NotifyGroupReservationAsync(group.ReservationIds, group.GuestLang, group.IsUpdate);
                break;
            case NotificationOutboxKind.StatusChanged:
                var status = Deserialize<StatusChangedPayload>(item);
                await notifier.NotifyStatusChangedAsync(status.ReservationId, status.OldStatus, status.NewStatus, status.GuestLang);
                break;
            case NotificationOutboxKind.AgencyCancellation:
                var agencyCancellation = Deserialize<AgencyCancellationPayload>(item);
                await notifier.NotifyAgencyCancellationAsync(agencyCancellation.ReservationId);
                break;
            case NotificationOutboxKind.CheckInReminders:
                await notifier.SendCheckInRemindersAsync();
                break;
            case NotificationOutboxKind.ContactMessage:
                var contact = Deserialize<ContactMessagePayload>(item);
                await (contactNotifier ?? throw new InvalidOperationException("İletişim bildiricisi kayıtlı değil."))
                    .NotifyAdminsAsync(contact.ContactMessageId);
                break;
            case NotificationOutboxKind.GuestCancellation:
                var cancellation = Deserialize<GuestCancellationPayload>(item);
                await (cancellationNotifier ?? throw new InvalidOperationException("İptal bildiricisi kayıtlı değil."))
                    .NotifyAdminsAsync(cancellation.ReservationId, cancellation.AlreadyCancelled);
                break;
            case NotificationOutboxKind.ChannexOutage:
                var outage = Deserialize<ChannexOutagePayload>(item);
                return await (channexOutageNotifier ?? throw new InvalidOperationException("Channex kesinti bildiricisi kayıtlı değil."))
                    .NotifyAdminsAsync(outage.NoticeId, outage.Stage, outage.Cause, outage.SinceUtc);
            case NotificationOutboxKind.ChannelSupport:
                await (channelSupportNotifier ?? throw new InvalidOperationException("Kanal destek bildiricisi kayıtlı değil."))
                    .NotifyAsync(Deserialize<ChannelSupportMail>(item));
                break;
            default:
                throw new InvalidOperationException($"Bilinmeyen bildirim türü: {item.Kind}");
        }
        return true;
    }

    private static DateOnly ReadBusinessDate(NotificationOutbox item)
    {
        if (item.PayloadJson is not null)
            return Deserialize<CheckInReminderPayload>(item).BusinessDate;
        // Compatibility with already queued Phase 4D daily events.
        if (item.IdempotencyKey.StartsWith("checkin:", StringComparison.Ordinal)
            && DateOnly.TryParseExact(item.IdempotencyKey["checkin:".Length..], "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date))
            return date;
        throw new InvalidOperationException("Reminder business date missing.");
    }

    private static T Deserialize<T>(NotificationOutbox item)
        => JsonSerializer.Deserialize<T>(item.PayloadJson ?? "")
           ?? throw new InvalidOperationException("Bildirim yükü çözümlenemedi.");

    // 30s, 1m, 2m, 4m, 8m ... capped at 1h.
    public static TimeSpan Backoff(int attempt)
        => TimeSpan.FromSeconds(Math.Min(30 * Math.Pow(2, attempt - 1), 3600));
}
