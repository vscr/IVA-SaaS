using IVA.HotelManagement.Core.Enums;
using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage KBS konaklayanı: rezervasyondaki her kişinin kimlik/pasaport bilgisi (Jandarma KBS bildirimi için).
/// SaaS: otele ait; belge numarası otel bazlı DataProtection ile şifreli (ISensitiveDataProtector), parmak izi otelin
/// kendi HMAC anahtarıyla — yalnız aynı rezervasyonda aynı belgenin iki kez girilmesini önlemek için.
/// </summary>
public class ReservationGuest : BaseEntity
{
    public int ReservationId { get; set; }
    public Reservation Reservation { get; set; } = null!;

    [Required, MaxLength(80)]
    public string FirstName { get; set; } = string.Empty;

    [Required, MaxLength(80)]
    public string LastName { get; set; } = string.Empty;

    public GuestDocumentType DocumentType { get; set; }

    // Kimlik/pasaport numarası yalnızca şifreli biçimde tutulur (ekranda son 4 hane).
    [Required]
    public string DocumentNumberEncrypted { get; set; } = string.Empty;

    [Required, MaxLength(64)]
    public string DocumentFingerprint { get; set; } = string.Empty;

    [Required, MaxLength(4)]
    public string DocumentLastFour { get; set; } = string.Empty;

    [MaxLength(80)]
    public string? CountryCode { get; set; }

    public DateTime? BirthDate { get; set; }

    [MaxLength(20)]
    public string? Phone { get; set; }

    [MaxLength(20)]
    public string? VehiclePlate { get; set; }

    public KbsNotificationStatus KbsStatus { get; set; } = KbsNotificationStatus.NotSent;
    public DateTime? KbsEntryAt { get; set; }
    public DateTime? KbsExitAt { get; set; }
    public int? KbsLastErrorCode { get; set; }

    [MaxLength(500)]
    public string? KbsLastMessage { get; set; }

    public ICollection<KbsNotificationLog> KbsLogs { get; set; } = new List<KbsNotificationLog>();
}
