namespace IVA.HotelManagement.Core.Entities;

// Platform catalog entries are global; hotel business records will reference TenantId separately.
public sealed class Tenant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    // Demo hotels may be deleted completely by the platform; Live hotels never. Existing hotels are Live.
    public TenantKind Kind { get; set; } = TenantKind.Live;
    // Platform-owned commercial entitlements, never tenant-editable site settings.
    public string? PackageName { get; set; }
    public string AllowedModulesJson { get; set; } = "[]";
    // Platform-owned webhook switch. A stored secret alone never enables inbound processing.
    public bool ChannexWebhookEnabled { get; set; }
    public string? ChannexWebhookExternalId { get; set; }
    public string? ChannexWebhookPropertyId { get; set; }
    public string? ChannexWebhookCallbackUrl { get; set; }
    public string? ChannexWebhookLastError { get; set; }
    public DateTime? ChannexWebhookUpdatedAt { get; set; }
    // IANA/Windows time zone id used to schedule this hotel's local-time jobs (e.g. 09:00 reminders).
    public string TimeZoneId { get; set; } = "Europe/Istanbul";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<TenantDomain> Domains { get; set; } = new List<TenantDomain>();
    public ICollection<TenantMembership> Memberships { get; set; } = new List<TenantMembership>();
}

public sealed class TenantDomain
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;
    public string Host { get; set; } = string.Empty;
    // Set only after domain ownership has been checked by the platform operator.
    public DateTime? VerifiedAt { get; set; }
    // The canonical host for this hotel. Exactly one domain per tenant is primary; the rest are aliases.
    public bool IsPrimary { get; set; }
}

public enum TenantRole { Owner = 1, Administrator = 2, Staff = 3, Agency = 4 }

public enum TenantKind { Demo = 1, Live = 2 }

// Platform-level audit of a deleted Demo hotel. It outlives the hotel, so it deliberately has no FK to
// Tenants and no "TenantId" column (export/restore/deletion treat every TenantId column as hotel data).
// Holds counts only: no guest, staff or account personal data.
public sealed class TenantDeletionRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeletedTenantId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public TenantKind Kind { get; set; }
    public DateTime DeletedAtUtc { get; set; }
    public string ActorUserId { get; set; } = string.Empty;
    public string ActorName { get; set; } = string.Empty;
    // {"Reservations": 12, ...}: rows removed per table (only non-zero tables).
    public string TableCountsJson { get; set; } = "{}";
    public int FileCount { get; set; }
    public int AccountsDeleted { get; set; }
    public int AccountsKept { get; set; }
}

public sealed class TenantMembership
{
    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;
    public string UserId { get; set; } = string.Empty;
    public ApplicationUser User { get; set; } = null!;
    public TenantRole Role { get; set; } = TenantRole.Staff;
    public bool IsActive { get; set; } = true;
}
