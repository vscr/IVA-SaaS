using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

public class ReservationEditDto
{
    public int Id { get; set; }

    [Required(ErrorMessage = "Oda seçimi zorunludur.")]
    [Display(Name = "Oda")]
    public int RoomId { get; set; }

    [Required(ErrorMessage = "Giriş tarihi zorunludur.")]
    [Display(Name = "Giriş Tarihi")]
    [DataType(DataType.Date)]
    public DateTime CheckInDate { get; set; }

    [Required(ErrorMessage = "Çıkış tarihi zorunludur.")]
    [Display(Name = "Çıkış Tarihi")]
    [DataType(DataType.Date)]
    public DateTime CheckOutDate { get; set; }

    [Required(ErrorMessage = "Ad Soyad zorunludur.")]
    [MaxLength(150, ErrorMessage = "Ad Soyad en fazla 150 karakter olabilir.")]
    [Display(Name = "Ad Soyad")]
    public string GuestName { get; set; } = string.Empty;

    [Display(Name = "Telefon")]
    public string? GuestPhone { get; set; }

    [Display(Name = "E-posta")]
    public string? GuestEmail { get; set; }

    [Display(Name = "Kimlik / Pasaport No")]
    [MaxLength(30, ErrorMessage = "Kimlik / pasaport numarası en fazla 30 karakter olabilir.")]
    public string? PassportNumber { get; set; }

    /// <summary>Kayıttaki numaranın türü (yalnız gösterim); kaydederken numaradan çıkarılır.</summary>
    public IVA.HotelManagement.Core.Enums.GuestDocumentType? IdentityDocumentType { get; set; }

    [Required(ErrorMessage = "Kişi sayısı zorunludur.")]
    [Range(1, 8, ErrorMessage = "Kişi sayısı 1–8 arasında olmalıdır.")]
    [Display(Name = "Kişi Sayısı")]
    public int GuestCount { get; set; }

    [Range(0, 8, ErrorMessage = "Çocuk sayısı 0–8 arasında olmalıdır.")]
    [Display(Name = "Çocuk Sayısı")]
    public int ChildCount { get; set; }

    public List<int>? ChildAges { get; set; }

    [Display(Name = "Kaynak")]
    public string Source { get; set; } = ReservationSources.Direct;

    [Display(Name = "Ödeme Yöntemi")]
    public string PaymentMethod { get; set; } = PaymentMethods.Cash;

    [Display(Name = "Durum")]
    public ReservationStatus Status { get; set; }

    [Display(Name = "Para Birimi")]
    public string Currency { get; set; } = "TL";

    [Display(Name = "Toplam Fiyat")]
    [Range(0, double.MaxValue, ErrorMessage = "Toplam fiyat negatif olamaz.")]
    public decimal TotalPrice { get; set; }

    [Display(Name = "Ödenen")]
    [Range(0, double.MaxValue, ErrorMessage = "Ödenen tutar negatif olamaz.")]
    public decimal PaidAmount { get; set; }

    [Display(Name = "Notlar")]
    [MaxLength(1000, ErrorMessage = "Notlar en fazla 1000 karakter olabilir.")]
    public string? Notes { get; set; }

    /// <summary>Yalnız panel oluşturma: boşsa Standart. Düzenlemede mevcut plan/koşul değiştirilmez.</summary>
    public int? RatePlanId { get; set; }

    // Yardımcı
    public string? RoomName { get; set; }
    public bool IsAdminOverride { get; set; } = false;
    public bool IncludesBreakfast { get; set; } = false;

    // Optimistic concurrency: the row version the form was loaded with (see ReservationService.VersionOf). A save is
    // refused when the reservation changed in between (e.g. moved to another room) instead of writing stale values
    // back over it. Null skips the check (server-side follow-up edits of a reservation created in the same request).
    public long? Version { get; set; }
}
