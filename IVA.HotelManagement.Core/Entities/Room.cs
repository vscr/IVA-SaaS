using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class Room : BaseEntity
{
    [Required]
    [MaxLength(10)]
    public string RoomCode { get; set; } = string.Empty;  // "101", "102", "103"

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;  // "Room 101"

    [MaxLength(4000)]
    public string? Description { get; set; }

    public int Capacity { get; set; }  // Max kişi sayısı (8'e kadar)

    [Range(0, double.MaxValue)]
    public decimal BasePrice { get; set; }  // Temel gecelik fiyat (TL)

    public bool IsActive { get; set; } = true;

    [MaxLength(250)]
    public string? ImageUrl { get; set; }

    public int BaseGuestCount { get; set; } = 2; // Standart kişi sayısı
    public int MaxChildren { get; set; }
    public int? RoomTypeId { get; set; }
    public RoomType? RoomType { get; set; }
    public decimal ExtraGuestPrice { get; set; } = 0; // Ekstra kişi başı gecelik ücret

    public decimal BreakfastPricePerPersonPerNight { get; set; } = 0;

    public int? AreaSqm { get; set; }

    [MaxLength(200)]
    public string? BedLayout { get; set; }

    [MaxLength(200)]
    public string? ViewDescription { get; set; }

    public bool PriceIncludesBreakfast { get; set; }

    // Navigation Properties
    public ICollection<Reservation> Reservations { get; set; } = new List<Reservation>();
    public ICollection<RoomPricing> RoomPricings { get; set; } = new List<RoomPricing>();
    public ICollection<RoomImage> Images { get; set; } = new List<RoomImage>();
    public ICollection<RoomTranslation> Translations { get; set; } = new List<RoomTranslation>();
    public ICollection<RoomFeature> Features { get; set; } = new List<RoomFeature>();
}
