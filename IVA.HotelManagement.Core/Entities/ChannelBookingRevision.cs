using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelBookingRevision : BaseEntity
{
    public int ChannelConnectionId { get; set; }
    public ChannelConnection ChannelConnection { get; set; } = null!;

    public int? ReservationId { get; set; }
    public Reservation? Reservation { get; set; }

    [Required, MaxLength(100)]
    public string ExternalRevisionId { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string ExternalBookingId { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string UniqueBookingId { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? OtaReservationCode { get; set; }

    [Required, MaxLength(20)]
    public string ChannelCode { get; set; } = string.Empty;

    public ChannelBookingRevisionStatus Status { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public DateTime? AcknowledgedAt { get; set; }
    public int AttemptCount { get; set; }

    [MaxLength(128)]
    public string? PayloadHash { get; set; }

    [MaxLength(2000)]
    public string? LastError { get; set; }
    // Whitelisted, normalized booking data encrypted with Data Protection; no card payloads.
    public string? ProtectedPayload { get; set; }
    public bool RequiresReview { get; set; }
    [MaxLength(30)]
    public string? OtaChannel { get; set; }
}
