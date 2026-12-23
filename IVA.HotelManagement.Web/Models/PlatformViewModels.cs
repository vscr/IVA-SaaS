using IVA.HotelManagement.Infrastructure.Services.Channels;

namespace IVA.HotelManagement.Web.Models;

public sealed class PlatformListViewModel
{
    public string? Query { get; set; }
    public string Status { get; set; } = "";   // "", "active", "draft"
    public int Total { get; set; }
    public int Active { get; set; }
    public int Draft { get; set; }
    public int Unverified { get; set; }
    public string Kind { get; set; } = "";     // "", "live", "demo"
    public int Live { get; set; }
    public int Demo { get; set; }
    public List<Row> Rows { get; set; } = new();

    public sealed class Row
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Slug { get; set; } = "";
        public bool HasDomain { get; set; }
        public string? Domain { get; set; }
        public bool DomainVerified { get; set; }
        public string? OwnerEmail { get; set; }
        public string? Package { get; set; }
        public bool IsActive { get; set; }
        public bool ChannelProblem { get; set; }
        public ChannexOutage? ChannexOutage { get; set; }
        public IVA.HotelManagement.Core.Entities.TenantKind HotelKind { get; set; }
        public bool CanOpen { get; set; }
        public string? SiteUrl { get; set; }
        public string? PanelUrl { get; set; }
    }
}

public sealed class PlatformDetailViewModel
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public bool IsActive { get; set; }
    public IVA.HotelManagement.Core.Entities.TenantKind HotelKind { get; set; }
    public string TimeZoneId { get; set; } = "Europe/Istanbul";

    public bool HasAddress { get; set; }
    public Guid? DomainId { get; set; }
    public string? Address { get; set; }
    public bool AddressVerified { get; set; }

    public string? OwnerEmail { get; set; }
    public string? OwnerName { get; set; }
    public bool OwnerActive { get; set; }

    public string? PackageName { get; set; }
    public string AllowedModulesJson { get; set; } = "[]";
    // Visibility is derived only from persisted platform grants. Submitted checkbox values are
    // deliberately ignored so a failed Modules POST cannot reveal integration controls.
    public bool ChannexModuleGranted =>
        IVA.HotelManagement.Core.Constants.ModuleKeys.ReadAllowed(AllowedModulesJson)
            .Contains(IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex);

    // Single Channex activation control (module grant + verified setup + remote webhook, one flow).
    public bool ChannexActive { get; set; }
    public bool ChannexSetupPending { get; set; }
    public bool ChannexConnectionError { get; set; }
    public bool ChannexRemotePresent { get; set; }
    public string? ChannexCallbackUrl { get; set; }
    public string? ChannexLastError { get; set; }
    public bool ChannelProblem { get; set; }
    public ChannexOutage? ChannexOutage { get; set; }
    public List<string> ChannexMissing { get; set; } = [];

    public bool OnlinePaymentGranted =>
        IVA.HotelManagement.Core.Constants.ModuleKeys.ReadAllowed(AllowedModulesJson)
            .Contains(IVA.HotelManagement.Core.Constants.ModuleKeys.OnlinePayment);
    public IVA.HotelManagement.Web.Services.TenantPaymentStatus? PaymentProvider { get; set; }

    // Tanıtım (demo) şeridi (docs/GUEST_ROOM_CARDS.md §5): yalnız platform açar/kapatır.
    public IVA.HotelManagement.Web.Services.TenantDemoNoticeStatus? DemoNotice { get; set; }

    // Google Vision (pasaport/kimlik okuma, docs/PASSPORT_OCR_VISION.md): yalnız platform girer; okuma için anahtar ve modül birlikte gerekir.
    public IVA.HotelManagement.Web.Services.TenantVisionStatus? Vision { get; set; }

    // Döviz kurları (ExchangeRate-API, docs/EXCHANGE_RATES_PLATFORM.md): otel bazlı anahtarı yalnız platform girer; otel görmez.
    public IVA.HotelManagement.Web.Services.TenantExchangeRateStatus? ExchangeRate { get; set; }
    public bool PassportOcrGranted =>
        IVA.HotelManagement.Core.Constants.ModuleKeys.ReadAllowed(AllowedModulesJson)
            .Contains(IVA.HotelManagement.Core.Constants.ModuleKeys.PassportOcr);

    public bool CanOpen => IsActive && HasAddress && AddressVerified;

    // Absolute URL to the hotel host (keeps the current port on the local pilot).
    public string? HotelUrl { get; set; }
    public string? PanelUrl { get; set; }

    // On a section save error: which section failed and its message (shown next to that section), plus the
    // user's submitted values so nothing they typed is lost. Null = no error (normal render from DB).
    public string? ErrorSection { get; set; }   // "general" | "address" | "owner" | "modules"
    public string? ErrorMessage { get; set; }
    public string? OwnerEmailInput { get; set; }             // preserves the owner-change input
    public string? AddressInput { get; set; }                // preserves the change-address input (never the saved address)
    public HashSet<string>? SelectedModulesInput { get; set; } // preserves the module checkboxes
}

public sealed class PlatformLeadsViewModel
{
    public IVA.HotelManagement.Core.Entities.PlatformLeadStatus? Status { get; init; }
    public string? Query { get; init; }
    public required IVA.HotelManagement.Infrastructure.Services.Tenancy.PlatformLeadPage Page { get; init; }
    public int Count(IVA.HotelManagement.Core.Entities.PlatformLeadStatus status) => Page.Counts.TryGetValue(status, out var n) ? n : 0;
    public int All => Page.Counts.Values.Sum();
}

public sealed class PlatformReleasesViewModel
{
    public required IVA.HotelManagement.Infrastructure.Services.Tenancy.ReleaseOverview Overview { get; init; }
}

public sealed record PlatformPaymentTestReservation(int Id, decimal Remaining);
public sealed record PlatformPaymentTestViewModel(Guid TenantId, string HotelName, IReadOnlyList<PlatformPaymentTestReservation> Reservations);
