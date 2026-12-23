using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelRatePlanMapping : BaseEntity
{
    public int ChannelRoomMappingId { get; set; }
    public ChannelRoomMapping ChannelRoomMapping { get; set; } = null!;

    [Required, MaxLength(50)]
    public string LocalRatePlanCode { get; set; } = "STANDARD";

    [Required, MaxLength(100)]
    public string ExternalRatePlanId { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string DisplayName { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
}
