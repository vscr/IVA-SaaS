using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// A Channex room type that aggregates one or more physical IVA rooms
/// (channel-layer only; the IVA domain still manages individual rooms).
/// count_of_rooms = number of active members. One STANDARD rate plan per type.
/// </summary>
public class ChannelRoomType : BaseEntity
{
    public int ChannelPropertyMappingId { get; set; }
    public ChannelPropertyMapping ChannelPropertyMapping { get; set; } = null!;

    /// <summary>Stable IVA-only key (e.g. room code or a group slug). Never exposed as the Channex title.</summary>
    [Required, MaxLength(100)]
    public string Code { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? ExternalRoomTypeId { get; set; }

    [MaxLength(100)]
    public string? ExternalRatePlanId { get; set; }

    [MaxLength(200)]
    public string? RatePlanDisplayName { get; set; }

    /// <summary>A create request may have reached Channex without its response reaching IVA.
    /// While set, synchronization reconciles the remote inventory and never blindly creates again.</summary>
    public bool RoomTypeCreatePending { get; set; }
    public bool RatePlanCreatePending { get; set; }

    /// <summary>Durable create evidence captured BEFORE the POST (survives process restart):
    /// the set of remote IDs that already existed (baseline) and a signature of exactly what was sent.
    /// Ownership is proven only for a remote record that is absent from the baseline AND matches the
    /// signature AND is unclaimed by another local type. Without this evidence no auto-adoption happens.
    /// </summary>
    public string? RoomTypeCreateBaselineJson { get; set; }
    [MaxLength(400)]
    public string? RoomTypeCreateSignature { get; set; }
    public string? RatePlanCreateBaselineJson { get; set; }
    [MaxLength(400)]
    public string? RatePlanCreateSignature { get; set; }

    public bool IsActive { get; set; } = true;

    public ICollection<ChannelRoomTypeMember> Members { get; set; } = new List<ChannelRoomTypeMember>();
}
