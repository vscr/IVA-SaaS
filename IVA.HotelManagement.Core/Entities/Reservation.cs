using IVA.HotelManagement.Core.Enums;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class Reservation : BaseEntity
{
    // Oda ilişkisi
    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    // Tarihler
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }

    // Misafir bilgileri
    [Required]
    [MaxLength(150)]
    public string GuestName { get; set; } = string.Empty;

    [MaxLength(20)]
    public string? GuestPhone { get; set; }

    [MaxLength(150)]
    public string? GuestEmail { get; set; }

    /// <summary>Yabancı misafirler için pasaport numarası (opsiyonel - check-in'i hızlandırmak için)</summary>
    /// <summary>Misafirin kimlik/pasaport numarası, otel bazlı şifreli (<see cref="IVA.HotelManagement.Core.Helpers.PassportProtection"/>).
    /// Girdi en çok 30 karakter; şifreli hali uzun olduğu için kolon 500.</summary>
    [MaxLength(500)]
    public string? PassportNumber { get; set; }

    /// <summary>Heritage: <see cref="PassportNumber"/>'daki numaranın türü (T.C. kimlik / pasaport). Null = numara yok ya da tür
    /// bilinmiyor (eski kayıt; <see cref="IVA.HotelManagement.Core.Helpers.GuestIdentity.Infer"/>).</summary>
    public IVA.HotelManagement.Core.Enums.GuestDocumentType? IdentityDocumentType { get; set; }

    [Range(1, 8)]
    public int GuestCount { get; set; }

    [Range(0, 8)]
    public int ChildCount { get; set; }

    [MaxLength(100)]
    public string? ChildAges { get; set; }

    public ICollection<ReservationExtraService> ExtraServices { get; set; } = new List<ReservationExtraService>();

    // Rezervasyon detayları
    public string Source { get; set; } = ReservationSources.Direct;
    public string PaymentMethod { get; set; } = PaymentMethods.Cash;
    public ReservationStatus Status { get; set; } = ReservationStatus.Pending;
    /// <summary>Resmi fatura kesildi işareti; fatura belgesi üretmez.</summary>
    public bool InvoiceIssued { get; set; }

    [MaxLength(10)]
    public string Currency { get; set; } = "TL";

    [Range(0, double.MaxValue)]
    public decimal TotalPrice { get; set; }

    [Range(0, double.MaxValue)]
    public decimal PaidAmount { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    public int? AgencyId { get; set; }
    public bool BreakfastIncluded { get; set; } = false;
    public Agency? Agency { get; set; }

    // Hesaplanan alanlar
    public int NightCount => (CheckOutDate - CheckInDate).Days;
    public int TotalGuestCount => GuestCount + ChildCount;
    public decimal RemainingBalance => TotalPrice - PaidAmount;
    public bool IsFullyPaid => PaidAmount >= TotalPrice;
    [MaxLength(500)]
    public string? ExternalId { get; set; }

    /// <summary>Importer authority, independent of the originating OTA. Null means unproven ownership.</summary>
    [MaxLength(50)]
    public string? ImportOwner { get; set; }

    /// <summary>Unguessable secret for guest links (confirmation, PDF, online payment). Shared by all rooms of a
    /// website group booking; assigned on insert by ApplicationDbContext when not set explicitly.</summary>
    [MaxLength(64)]
    public string? GuestAccessToken { get; set; }

    public ICollection<Payment> Payments { get; set; } = new List<Payment>();

    /// <summary>Heritage tahsilat defteri; PaidAmount bu satırların toplamıdır (PaymentLedger).</summary>
    public ICollection<PaymentEntry> PaymentEntries { get; set; } = new List<PaymentEntry>();

    // ===== İptal / ön ödeme koşulu (Heritage) — rezervasyon anında DONDURULUR =====
    // Otel sezonları sonradan değiştirse de bu alanlar değişmez; misafire o an gösterilen koşul budur.
    // Panelden ya da kanaldan girilen kayıtlarda boş kalır (koşul yalnız sitedeki misafir akışında çözülür).

    /// <summary>Koşulun kayıtlı adı (sezon adı ya da "Genel koşullar"/"Grup rezervasyonu").</summary>
    [MaxLength(100)]
    public string? CancellationPolicyName { get; set; }

    /// <summary>Bu tarihe kadar (dahil) ücretsiz iptal. Rezervasyon anında süre geçmişse yine yazılır; metin "hak yok" der.</summary>
    public DateTime? FreeCancellationUntil { get; set; }

    /// <summary>Ön ödemenin karşılığı olan gece sayısı (konaklama süresine göre kırpılmış).</summary>
    public int PrepaymentNights { get; set; }

    /// <summary>Ön ödeme tutarı: ilk N gecenin gerçek fiyatı (çocuk ücreti dahil, ek hizmetler hariç).</summary>
    [Range(0, double.MaxValue)]
    public decimal PrepaymentAmount { get; set; }

    /// <summary>Misafirin dilinde, ona gösterilen koşul metni (satır ayracı "\n").</summary>
    [MaxLength(1500)]
    public string? CancellationPolicyText { get; set; }

    // ===== Fiyat planı (Heritage) — rezervasyon anında DONDURULUR; plan sonradan değişse/silinse de kalır =====

    /// <summary>Seçilen fiyat planının adı (varsayılan dilde). Standart fiyatta boş.</summary>
    [MaxLength(100)]
    public string? RatePlanName { get; set; }

    /// <summary>İade edilmez planla alındı: ücretsiz iptal yok, ön ödeme konaklamanın tamamı.</summary>
    public bool NonRefundable { get; set; }

    /// <summary>Dondurulan pansiyon tipi (misafir sitesi/panel kaydı). Boş = eski kayıt, kanal ya da acente rezervasyonu;
    /// gösterimde boşsa ve BreakfastIncluded doğruysa "Kahvaltı dahil" yazılır.</summary>
    public BoardType? BoardType { get; set; }

    // ===== Vergi dökümü (Heritage TaxPolicy) — rezervasyon anında dondurulan oranlar (%) =====
    // Null = döküm kapalıyken ya da panelden/kanaldan alınmış (döküm gösterilmez). Tutarlar TotalPrice'tan TaxBreakdown ile.
    [Precision(5, 2)]
    public decimal? TaxVatRate { get; set; }

    [Precision(5, 2)]
    public decimal? TaxAccommodationRate { get; set; }

    // ===== Koşul onayı (Heritage LegalConsent) — yalnız misafir sitesi kaydında; panel/acente/kanal kaydında boş =====

    /// <summary>Misafirin yasal metinleri onayladığı an (UTC).</summary>
    public DateTime? TermsAcceptedAt { get; set; }

    /// <summary>Onaylanan metinlerin sürümü (<c>LegalConsent.Version</c>): misafir hangi metni onayladı.</summary>
    [MaxLength(40)]
    public string? TermsVersion { get; set; }

    /// <summary>Metinlerin gösterildiği dil.</summary>
    [MaxLength(5)]
    public string? TermsLanguage { get; set; }

    // ===== Misafir iptal talebi (Heritage takip sayfası) =====
    // Heritage yalnız e-posta atar; SaaS'ta talep kayda yazılır: e-posta kapalı/başarısız olsa da panelde görünür ve
    // misafir takip sayfasında "talebiniz alındı" kalıcıdır. Rezervasyon bu talep ile iptal edilmez.

    /// <summary>Misafirin takip sayfasından iptal talep ettiği an (UTC); talep yoksa boş.</summary>
    public DateTime? CancellationRequestedAt { get; set; }

    /// <summary>Talebe eklenen isteğe bağlı misafir mesajı (ham metin, en çok 500 karakter).</summary>
    [MaxLength(500)]
    public string? CancellationRequestMessage { get; set; }

    /// <summary>KBS konaklayanları (Heritage; Günlük KBS ekranından girilir).</summary>
    public ICollection<ReservationGuest> Guests { get; set; } = new List<ReservationGuest>();
}
