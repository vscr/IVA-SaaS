using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelSyncOutbox : BaseEntity
{
    public int ChannelConnectionId { get; set; }
    public ChannelConnection ChannelConnection { get; set; } = null!;

    public ChannelSyncOperation Operation { get; set; }
    public ChannelSyncStatus Status { get; set; } = ChannelSyncStatus.Pending;

    [Required, MaxLength(200)]
    public string IdempotencyKey { get; set; } = string.Empty;

    [MaxLength(50)]
    public string? AggregateType { get; set; }

    [MaxLength(100)]
    public string? AggregateId { get; set; }

    public string? PayloadJson { get; set; }
    public int AttemptCount { get; set; }
    public DateTime AvailableAt { get; set; } = DateTime.UtcNow;
    public DateTime? ProcessingStartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }
}
