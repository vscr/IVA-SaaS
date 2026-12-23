using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Entities;

// Ödeme sağlayıcısı bilgisinin kim tarafından ne zaman değiştirildiği. Anahtar değeri yazılmaz; yalnız son dört hanesi.
public class PaymentCredentialAudit : ITenantOwned
{
    public const string SourcePlatform = "Platform";
    public const string SourceOwner = "Owner";

    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = string.Empty;
    public string? ActorUserId { get; set; }
    public string ActorEmail { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string? ApiKeyEnding { get; set; }
    public bool KeysChanged { get; set; }
    public bool EnvironmentChanged { get; set; }
    public bool EnabledChanged { get; set; }
}
