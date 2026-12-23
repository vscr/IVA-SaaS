using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelConnection : BaseEntity
{
    [Required, MaxLength(50)]
    public string ProviderCode { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, MaxLength(250)]
    public string ApiBaseUrl { get; set; } = string.Empty;

    [MaxLength(4000)]
    public string? ProtectedApiKey { get; set; }

    public bool IsEnabled { get; set; }
    public DateTime? LastSyncAttemptAt { get; set; }
    public DateTime? LastSuccessfulSyncAt { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }

    public ICollection<ChannelPropertyMapping> Properties { get; set; } = new List<ChannelPropertyMapping>();
    public ICollection<ChannelBookingRevision> BookingRevisions { get; set; } = new List<ChannelBookingRevision>();
    public ICollection<ChannelSyncOutbox> OutboxItems { get; set; } = new List<ChannelSyncOutbox>();
    public ICollection<ChannelSyncIssue> SyncIssues { get; set; } = new List<ChannelSyncIssue>();
}
