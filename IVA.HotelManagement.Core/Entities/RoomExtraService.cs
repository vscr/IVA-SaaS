namespace IVA.HotelManagement.Core.Entities;

public class RoomExtraService : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int RoomId { get; set; }
    public int ExtraServiceId { get; set; }
    public decimal Price { get; set; }

    public Room Room { get; set; } = null!;
    public ExtraService ExtraService { get; set; } = null!;
}