namespace IVA.HotelManagement.Core.Entities;

public sealed class ChannexSyncState : BaseEntity
{
    public int ChannelConnectionId { get; set; }
    public ChannelConnection ChannelConnection { get; set; } = null!;
    public string PlannedInventoryJson { get; set; } = "[]";
    public DateTime? LastFullPushAt { get; set; }
    public DateTime? LastFeedPollAt { get; set; }
    public DateTime? LastReadbackAt { get; set; }
    public string? LastReadbackError { get; set; }
    /// <summary>"full", "full_primary", "partial" or "failed" (see ChannexReadbackStatus); LastReadbackError holds the
    /// errors or the partial / primary-only note. Null until the first read-back after this column was added.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(20)]
    public string? LastReadbackStatus { get; set; }
}
