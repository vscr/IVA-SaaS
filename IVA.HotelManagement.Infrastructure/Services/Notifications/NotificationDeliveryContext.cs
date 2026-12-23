namespace IVA.HotelManagement.Infrastructure.Services.Notifications;

// Scoped: the processor and notifier share delivery policy without changing direct callers.
public sealed class NotificationDeliveryContext
{
    public bool IsOutboxDelivery { get; set; }
    public DateOnly? BusinessDate { get; set; }
}
