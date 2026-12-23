using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>One physical IVA room that belongs to a <see cref="ChannelRoomType"/>.</summary>
public class ChannelRoomTypeMember : BaseEntity
{
    public int ChannelRoomTypeId { get; set; }
    public ChannelRoomType ChannelRoomType { get; set; } = null!;

    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    public bool IsActive { get; set; } = true;
}
