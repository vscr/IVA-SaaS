namespace IVA.HotelManagement.Core.DTOs;

public class RoomDetailDto
{
    public int Id { get; set; }
    public int? RoomTypeId { get; set; }
    public string? RoomTypeName { get; set; }
    public int MaxChildren { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int Capacity { get; set; }
    public decimal BasePrice { get; set; }
    public decimal CurrentPrice { get; set; }
    public string? ImageUrl { get; set; }
    public bool IsActive { get; set; }
    public int BaseGuestCount { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public int? AreaSqm { get; set; }
    public string? BedLayout { get; set; }
    public string? ViewDescription { get; set; }
    public bool PriceIncludesBreakfast { get; set; }

    // Müsaitlik bilgisi için
    public List<ReservedDateRange> ReservedDates { get; set; } = new();

    public List<RoomImageDto> Images { get; set; } = new();

    public List<RoomAmenityDto> Amenities { get; set; } = new();

    public List<RoomFeatureDto> Features { get; set; } = new();
}

public class ReservedDateRange
{
    public DateTime CheckIn { get; set; }
    public DateTime CheckOut { get; set; }
    public string Status { get; set; } = string.Empty;
}
