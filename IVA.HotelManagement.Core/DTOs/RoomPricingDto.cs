using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class RoomPricingDto
{
    public int? Id { get; set; }

    [Required(ErrorMessage = "Oda seçimi zorunludur.")]
    public int RoomId { get; set; }

    // Yeni sezon fiyatı oluştururken birden fazla oda seçimi için kullanılır.
    // Edit ekranında geriye uyumluluk için RoomId kullanılmaya devam eder.
    public List<int> RoomIds { get; set; } = new();

    [Required(ErrorMessage = "Başlangıç tarihi zorunludur.")]
    [DataType(DataType.Date)]
    [Display(Name = "Başlangıç")]
    public DateTime StartDate { get; set; }

    [Required(ErrorMessage = "Bitiş tarihi zorunludur.")]
    [DataType(DataType.Date)]
    [Display(Name = "Bitiş")]
    public DateTime EndDate { get; set; }

    [Required(ErrorMessage = "Fiyat zorunludur.")]
    [Range(0.01, double.MaxValue, ErrorMessage = "Fiyat sıfırdan büyük olmalıdır.")]
    [Display(Name = "Gecelik Fiyat (₺)")]
    public decimal Price { get; set; }

    [MaxLength(100, ErrorMessage = "Sezon adı en fazla 100 karakter olabilir.")]
    [Display(Name = "Sezon Adı")]
    public string? SeasonName { get; set; }

    // Yardımcı
    public string? RoomName { get; set; }
    public string? RoomCode { get; set; }
}

public class RoomPricingListDto
{
    public int RoomId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public decimal BasePrice { get; set; }
    public List<RoomPricingDto> Pricings { get; set; } = new();
}

/// <summary>Gecenin fiyatı: o geceyi kapsayan sezon (bitiş dahil) varsa onun fiyatı ve adı, yoksa odanın temel fiyatı.</summary>
public sealed record RoomPriceNight(DateTime Date, decimal Price, bool IsSeason, string? SeasonName);

/// <summary>
/// Misafir oda bedelinin kırılımı (22.11.2026, fiyat sadeleştirme 2. aşama): <c>RoomPricingService.CalculateTotalPriceAsync</c>
/// toplamı bu kırılımın <see cref="Total"/>'ıdır (tek hesap). Ekstra kişi ücreti standart kişiyi aşan her kişi için her gece.
/// Fiyat seçeneği yüzdesi, çocuk ücreti ve ek hizmetler burada yoktur (rezervasyon teklifinde uygulanır).
/// </summary>
public sealed record RoomPriceBreakdown(int RoomId, string RoomName, decimal BasePrice, int BaseGuestCount, decimal ExtraGuestPrice,
    bool PriceIncludesBreakfast, IReadOnlyList<RoomPriceNight> Nights, int ExtraGuests, decimal ExtraGuestTotal)
{
    public decimal NightsTotal => Nights.Sum(n => n.Price);
    public decimal Total => NightsTotal + ExtraGuestTotal;
}
