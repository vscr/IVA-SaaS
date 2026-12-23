using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Infrastructure.Services.Notifications;

// Serialized into NotificationOutbox.PayloadJson by producers and read back by the delivery worker.
public sealed record NewReservationPayload(int ReservationId, string? GuestLang, bool IsUpdate);
public sealed record GroupReservationPayload(List<int> ReservationIds, string? GuestLang, bool IsUpdate);
public sealed record StatusChangedPayload(int ReservationId, string OldStatus, string NewStatus, string? GuestLang);
public sealed record CheckInReminderPayload(DateOnly BusinessDate);
public sealed record ContactMessagePayload(int ContactMessageId);
public sealed record GuestCancellationPayload(int ReservationId, bool AlreadyCancelled);
// Channex outage notice of the producing tenant; holds no raw error text, key or remote id.
public sealed record ChannexOutagePayload(int NoticeId, ChannexOutageMailStage Stage, ChannexOutageCause Cause, DateTime SinceUtc);

public sealed record AgencyCancellationPayload(int ReservationId);
