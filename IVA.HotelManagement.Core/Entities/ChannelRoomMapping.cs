using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelRoomMapping : BaseEntity
{
    public int ChannelPropertyMappingId { get; set; }
    public ChannelPropertyMapping ChannelPropertyMapping { get; set; } = null!;

    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    [Required, MaxLength(100)]
    public string ExternalRoomTypeId { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
    public ICollection<ChannelRatePlanMapping> RatePlanMappings { get; set; } = new List<ChannelRatePlanMapping>();
}
