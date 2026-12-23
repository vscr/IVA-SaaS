namespace IVA.HotelManagement.Core.Entities;

public class AgencyRoomPrice : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int AgencyId { get; set; }
    public int RoomId { get; set; }
    public decimal PricePerNight { get; set; }

    public Agency Agency { get; set; } = null!;
    public Room Room { get; set; } = null!;
}