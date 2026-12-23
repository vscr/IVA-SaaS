using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelSyncIssue : BaseEntity
{
    public int ChannelConnectionId { get; set; }
    public ChannelConnection ChannelConnection { get; set; } = null!;

    public ChannelSyncIssueSeverity Severity { get; set; }

    [Required, MaxLength(100)]
    public string IssueType { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? ExternalReference { get; set; }

    [Required, MaxLength(2000)]
    public string Message { get; set; } = string.Empty;

    public bool IsResolved { get; set; }
    public DateTime? ResolvedAt { get; set; }
}
