namespace IVA.HotelManagement.Core.Entities;

/// <summary>An inclusive OTA arrival restriction for one Channex room type.</summary>
public class ChannelStayRestriction : BaseEntity
{
    public int ChannelRoomTypeId { get; set; }
    public ChannelRoomType ChannelRoomType { get; set; } = null!;
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public int MinStayArrival { get; set; } = 1;
    public bool ClosedToArrival { get; set; }
    public bool ClosedToDeparture { get; set; }
}
