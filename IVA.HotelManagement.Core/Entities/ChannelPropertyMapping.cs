using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class ChannelPropertyMapping : BaseEntity
{
    public int ChannelConnectionId { get; set; }
    public ChannelConnection ChannelConnection { get; set; } = null!;

    [Required, MaxLength(100)]
    public string LocalPropertyKey { get; set; } = "default";

    [Required, MaxLength(100)]
    public string ExternalPropertyId { get; set; } = string.Empty;

    [Required, MaxLength(200)]
    public string PropertyName { get; set; } = string.Empty;

    public bool IsActive { get; set; } = true;
    // Browser-import feature (legacy 1:1 room mapping).
    public ICollection<ChannelRoomMapping> RoomMappings { get; set; } = new List<ChannelRoomMapping>();
    // Channex aggregation: room types grouping physical rooms.
    public ICollection<ChannelRoomType> RoomTypes { get; set; } = new List<ChannelRoomType>();
}
