using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class RoomListDto
{
    public int Id { get; set; }
    public int? RoomTypeId { get; set; }
    public string? RoomTypeName { get; set; }
    public int RoomTypeSortOrder { get; set; }
    public int MaxChildren { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    [Required(ErrorMessage = "Oda adı 1–100 karakter olmalıdır.")]
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int Capacity { get; set; }
    public decimal BasePrice { get; set; }
    public decimal CurrentPrice { get; set; } // Bugün geçerli sezon fiyatı, yoksa BasePrice
    public string? ImageUrl { get; set; }
    public bool IsActive { get; set; }
    public int BaseGuestCount { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public int? AreaSqm { get; set; }
    public string? BedLayout { get; set; }
    public string? ViewDescription { get; set; }
    public bool PriceIncludesBreakfast { get; set; }
    public List<RoomImageDto>? Images { get; set; }
    public List<RoomAmenityDto> Amenities { get; set; } = new();
    public RoomFormOptions? Options { get; set; }
}
