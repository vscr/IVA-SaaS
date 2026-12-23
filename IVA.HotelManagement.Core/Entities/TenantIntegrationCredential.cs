using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Entities;

// Per-hotel integration secrets entered from the tenant panel (e.g. Channex ApiKey/PropertyId),
// stored encrypted (ASP.NET DataProtection) rather than in deployment configuration. One row per
// (tenant, section). The payload is opaque encrypted JSON for the section's options type.
public class TenantIntegrationCredential : ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public string Section { get; set; } = string.Empty; // e.g. "Channex"
    public string ProtectedPayload { get; set; } = string.Empty; // DataProtection-protected JSON
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
