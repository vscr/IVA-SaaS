namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Oda ↔ Feature bağ tablosu.
/// Adet (Quantity) ve sıra (SortOrder) odaya özeldir.
/// </summary>
public class RoomFeature : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int RoomId { get; set; }
    public int? FeatureId { get; set; }
    public int Quantity { get; set; } = 1;
    public int SortOrder { get; set; } = 0;

    // Navigation
    public Room Room { get; set; } = null!;
    public Feature? Feature { get; set; }
}