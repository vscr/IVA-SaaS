namespace IVA.HotelManagement.Core.Entities;

public enum PlatformLeadStatus { New = 1, Contacted = 2, Closed = 3, Invalid = 4 }

// Tanıtım sitesinin iletişim formundan gelen potansiyel müşteri (platform geneli, otele bağlı değil). KVKK için
// yalnız formdaki alanlar tutulur: IP, tarayıcı bilgisi veya çerez saklanmaz. Hotel export/restore kapsamı dışında.
public sealed class PlatformLead
{
    public const int NameMax = 100, HotelNameMax = 150, EmailMax = 254, PhoneMax = 30, MessageMax = 4000,
        ConsentTextVersionMax = 50, SourcePageMax = 300, NotesMax = 8000, ActorMax = 256, IdempotencyKeyMax = 100;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string HotelName { get; set; } = "";
    public string Email { get; set; } = "";
    public string? Phone { get; set; }
    public int? RoomCount { get; set; }
    public string Message { get; set; } = "";
    public bool Consent { get; set; }
    public string? ConsentTextVersion { get; set; }
    public string? SourcePage { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime ReceivedAtUtc { get; set; }
    public PlatformLeadStatus Status { get; set; } = PlatformLeadStatus.New;
    public string Notes { get; set; } = "";
    public DateTime? UpdatedAtUtc { get; set; }
    public string? UpdatedBy { get; set; }
    // Mükerrer koruması: istemcinin Idempotency-Key başlığı ve aynı içeriğin (e-posta, otel, mesaj) SHA-256 özeti.
    public string? IdempotencyKey { get; set; }
    public string ContentHash { get; set; } = "";
}
