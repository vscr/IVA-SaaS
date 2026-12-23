using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

/// <summary>
/// Otelin mutlak adresini platform kaydından (TenantDomains) üretir. İstek dışında da (bildirim kuyruğu, iCal, Channex
/// kesinti e-postası) çalışır; adres kapsam başına bir kez okunur. Kural <see cref="TenantSiteAddressRule"/>'dadır.
/// </summary>
public sealed class TenantSiteAddress(
    ApplicationDbContext db,
    ITenantContext tenant,
    IRequestOriginAccessor? request = null,
    IConfiguration? configuration = null,
    ILogger<TenantSiteAddress>? logger = null) : ITenantSiteAddress
{
    // Yerel geliştirme/demo host'ları (*.localhost, *.test) için arka plan bağlantılarının portu (ör. 5110).
    public const string LocalPortKey = "Tenancy:LocalSitePort";

    private Guid? loadedFor;
    private string? host;
    private bool warned;

    public async Task<string?> GetBaseUrlAsync(CancellationToken ct = default)
    {
        if (!tenant.IsResolved) return null;
        var tenantId = tenant.Tenant.Id;
        if (loadedFor != tenantId)
        {
            var domains = await db.TenantDomains.AsNoTracking().Where(d => d.TenantId == tenantId)
                .Select(d => new TenantSiteAddressRule.Domain(d.Host, d.IsPrimary, d.VerifiedAt != null))
                .ToListAsync(ct);
            host = TenantSiteAddressRule.PickHost(domains);
            loadedFor = tenantId;
        }

        // Başka bir otelin ya da platform konsolunun isteği bu otelin adresi yerine asla kullanılmaz.
        var origin = request?.Current;
        if (origin?.TenantId != tenantId) origin = null;
        var url = TenantSiteAddressRule.BaseUrl(host, origin, configuration?.GetValue<int?>(LocalPortKey));
        if (host == null && !warned)
        {
            warned = true; // kapsam başına bir uyarı
            logger?.LogWarning(url == null
                ? "Otelin platformda doğrulanmış adresi yok; mutlak bağlantı üretilmedi ({TenantId})."
                : "Otelin platformda doğrulanmış adresi yok; istek adresi kullanıldı ({TenantId}).", tenantId);
        }
        return url;
    }
}

/// <summary>
/// Adres kuralı (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"):
/// 1. Host: otelin platformdaki doğrulanmış adresi; birden fazlaysa birincil (IsPrimary) olan, sonra alfabetik ilk.
///    Doğrulanmamış adres trafik almadığından (TenantHostMiddleware 404) bağlantıda kullanılmaz.
/// 2. Gerçek alan adı her zaman <c>https://host</c> (port yok); istek şeması/proxy başlıkları buna karışmaz.
/// 3. Yerel/test host'u (<c>localhost</c>, <c>*.localhost</c>, <c>*.test</c>): o host'a gelen istekte isteğin şeması ve
///    portu; istek dışında <c>http://host</c> + <c>Tenancy:LocalSitePort</c> (varsa).
/// 4. Doğrulanmış adres yoksa: aynı otelin isteğinde istek adresi; istek dışında null (bağlantı üretilmez).
///    example.com gibi bir yer tutucuya hiçbir durumda düşülmez.
/// </summary>
public static class TenantSiteAddressRule
{
    public sealed record Domain(string Host, bool IsPrimary, bool Verified);

    public static string? PickHost(IEnumerable<Domain> domains) => domains
        .Where(d => d.Verified && !string.IsNullOrWhiteSpace(d.Host))
        .OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host, StringComparer.Ordinal)
        .Select(d => d.Host.Trim().ToLowerInvariant()).FirstOrDefault();

    public static bool IsLocalHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".test", StringComparison.OrdinalIgnoreCase);

    public static string? BaseUrl(string? domainHost, RequestOrigin? request, int? localPort = null)
    {
        if (domainHost != null)
        {
            if (!IsLocalHost(domainHost)) return "https://" + domainHost;
            return request != null && string.Equals(request.Host, domainHost, StringComparison.OrdinalIgnoreCase)
                ? Origin(request.Scheme, domainHost, request.Port)
                : Origin("http", domainHost, localPort);
        }
        return request == null || string.IsNullOrWhiteSpace(request.Host) ? null : Origin(request.Scheme, request.Host, request.Port);
    }

    private static string Origin(string scheme, string host, int? port)
    {
        scheme = string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
        var standard = scheme == "https" ? 443 : 80;
        return port is int p && p > 0 && p != standard ? $"{scheme}://{host}:{p}" : $"{scheme}://{host}";
    }
}
