using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class RoomPricing : BaseEntity
{
    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    [Range(0, double.MaxValue)]
    public decimal Price { get; set; }  // Bu dönem için gecelik fiyat

    [MaxLength(100)]
    public string? SeasonName { get; set; }  // "Yaz Sezonu", "Kış", vb.
}