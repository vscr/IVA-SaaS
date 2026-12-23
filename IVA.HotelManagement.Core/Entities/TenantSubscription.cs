namespace IVA.HotelManagement.Core.Entities;

public enum SubscriptionState { Active = 1, Suspended = 2, Cancelled = 3 }

// Platform-owned commercial records; these are deliberately separate from hotel settings and payments.
// HotelId is a platform catalog FK, not the TenantId marker used by hotel export/restore.
public sealed class TenantSubscription
{
    public Guid HotelId { get; set; }
    public DateOnly PeriodStart { get; set; }
    public DateOnly PeriodEnd { get; set; }
    public decimal Fee { get; set; }
    public SubscriptionState State { get; set; } = SubscriptionState.Active;
    public long Revision { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class TenantSubscriptionChange
{
    public Guid HotelId { get; set; }
    public long Revision { get; set; }
    public string ActorUserId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public DateTime ChangedAtUtc { get; set; }
    public string Reason { get; set; } = "";
    public string? BeforeJson { get; set; }
    public string AfterJson { get; set; } = "";
}
