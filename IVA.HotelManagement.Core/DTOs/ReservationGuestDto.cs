using IVA.HotelManagement.Core.Enums;
using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class ReservationGuestDto
{
    public int Id { get; set; }
    public int ReservationId { get; set; }
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public GuestDocumentType DocumentType { get; set; }
    public string MaskedDocumentNumber { get; set; } = string.Empty;
    public string? CountryCode { get; set; }
    public DateTime? BirthDate { get; set; }
    public string? Phone { get; set; }
    public string? VehiclePlate { get; set; }
    public KbsNotificationStatus KbsStatus { get; set; }
    public DateTime? KbsEntryAt { get; set; }
    public DateTime? KbsExitAt { get; set; }
    public int? KbsLastErrorCode { get; set; }
    public string? KbsLastMessage { get; set; }

    // Son giriş/çıkış denemesinin sonucu — "KBS Durumu" kolonu bunu gösterir.
    // Kaynak: en son Entry/Exit KbsNotificationLog kaydı (Update kayıtları hariç).
    public string? LastKbsOperation { get; set; }   // "Entry" | "Exit" | null
    public bool? LastKbsSuccess { get; set; }
}

public class ReservationGuestInputDto
{
    public int ReservationId { get; set; }

    // Ad/soyad Türk kimlikte zorunlu değil (KBS adı MERNIS'ten çeker) — doğrulama AddAsync'te
    // belge türüne göre yapılır. Yabancı için zorunluluk orada kontrol edilir.
    [MaxLength(80)]
    public string? FirstName { get; set; }

    [MaxLength(80)]
    public string? LastName { get; set; }

    [Required]
    public GuestDocumentType DocumentType { get; set; }

    // Not [Required]: Ekleme'de boş belge no servis katmanında (AddAsync) reddedilir;
    // Düzenleme'de ise boş bırakmak "mevcut belgeyi koru" anlamına gelir.
    [MaxLength(30)]
    public string DocumentNumber { get; set; } = string.Empty;

    [MaxLength(80)]
    public string? CountryCode { get; set; }

    [DataType(DataType.Date)]
    public DateTime? BirthDate { get; set; }

    [MaxLength(20)]
    public string? Phone { get; set; }

    [MaxLength(20)]
    public string? VehiclePlate { get; set; }
}
