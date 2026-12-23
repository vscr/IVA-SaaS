namespace IVA.HotelManagement.Core.DTOs;

public class RoomFeatureDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string IconClass { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public int SortOrder { get; set; }
    public string Name { get; set; } = string.Empty; // aktif dile göre çevrilmiş
}