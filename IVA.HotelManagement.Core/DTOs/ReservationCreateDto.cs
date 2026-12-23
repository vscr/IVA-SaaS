using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

public class ReservationCreateDto
{
    public int RoomId { get; set; }

    // Çoklu oda rezervasyonu için ek oda ID'leri (dinamik, N oda desteği)
    public List<int> AdditionalRoomIds { get; set; } = new();

    public string? ExternalId { get; set; }

    [DataType(DataType.Date)]
    public DateTime CheckInDate { get; set; }

    [DataType(DataType.Date)]
    public DateTime CheckOutDate { get; set; }

    [MaxLength(150)]
    public string GuestName { get; set; } = string.Empty;

    public string? GuestPhone { get; set; }

    public string? GuestEmail { get; set; }

    /// <summary>Opsiyonel - check-in sürecini hızlandırmak için</summary>
    [MaxLength(30)]
    public string? PassportNumber { get; set; }

    /// <summary>Numaranın türü (T.C. kimlik / pasaport); null ise numaradan çıkarılır.</summary>
    public IVA.HotelManagement.Core.Enums.GuestDocumentType? IdentityDocumentType { get; set; }

    public int GuestCount { get; set; } = 1;

    [Range(0, 8)]
    public int ChildCount { get; set; }

    public List<int>? ChildAges { get; set; }

    public string Source { get; set; } = ReservationSources.Direct;

    public string PaymentMethod { get; set; } = PaymentMethods.BankTransfer;

    [MaxLength(1000)]
    public string? Notes { get; set; }

    // Hesaplanan (form'da gösterilecek)
    public string? RoomName { get; set; }
    public decimal BasePrice { get; set; }
    public int RoomCapacity { get; set; }
    public bool IsAdminOverride { get; set; } = false;
    public decimal? TotalPriceOverride { get; set; }

    /// <summary>İptal koşulunu seçen yetişkin sayısı: grupta grubun toplamı (Heritage). Boşsa GuestCount.
    /// Sunucu tarafında doldurulur; misafir girdisinden bağlanmaz.</summary>
    public int? PolicyGuestCount { get; set; }

    /// <summary>Seçilen fiyat planı; boşsa Standart. Panelde yetkili toplamı değiştirebilir; plan/koşul yine dondurulur.</summary>
    public int? RatePlanId { get; set; }

    /// <summary>Koşul onayı (Heritage): sunucu, gösterilen sürüm güncelse doldurur; misafir girdisinden bağlanmaz.</summary>
    public DateTime? TermsAcceptedAt { get; set; }
    public string? TermsVersion { get; set; }
    public string? TermsLanguage { get; set; }

    // Seçilen ek hizmetler
    public List<SelectedExtraServiceDto> SelectedExtraServices { get; set; } = new();
}

public class SelectedExtraServiceDto
{
    public int ExtraServiceId { get; set; }
    public decimal Price { get; set; }
    public ExtraServicePricingType PricingType { get; set; }
    public decimal TotalAmount { get; set; }
    public string ExtraServiceName { get; set; } = string.Empty;
}
