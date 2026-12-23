namespace IVA.HotelManagement.Core.Entities;

// A feed conflict remains visible until a later successful reconciliation resolves it.
public sealed class ICalSyncIssue : BaseEntity
{
    public int RoomId { get; set; }
    public string Source { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Message { get; set; } = string.Empty;
    public bool IsResolved { get; set; }
}
