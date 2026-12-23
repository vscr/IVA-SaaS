namespace IVA.HotelManagement.Core.Entities;

public enum PlatformCollectionMethod { BankTransfer = 1, Cash = 2, Card = 3, Other = 4 }

// Global commercial ledger. HotelId deliberately stays outside TenantId-based hotel export/restore.
public sealed class PlatformCollection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HotelId { get; set; }
    public Guid OperationId { get; set; }
    public long SubscriptionRevision { get; set; }
    public DateOnly OccurredOn { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    public PlatformCollectionMethod Method { get; set; }
    public string Note { get; set; } = "";
    public Guid? ReversalOfId { get; set; }
    public string ActorUserId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
}
