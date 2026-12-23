using System.Globalization;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public static class TenantNames
{
    public static string NormalizeSlug(string value)
    {
        var slug = value.Trim().ToLowerInvariant();
        if (!Regex.IsMatch(slug, "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Otel kısa adı 1–63 harf, rakam veya tire içermelidir.", nameof(value));
        return slug;
    }

    // Accept a host name only: never a URL, port, wildcard, arbitrary suffix, or forwarding header.
    public static string NormalizeHost(string value)
    {
        var host = value.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(host) || host.IndexOfAny(['/', '\\', ':', '@', '*', '?', '#']) >= 0)
            throw new ArgumentException("Geçerli bir domain adı girin.", nameof(value));
        host = new IdnMapping().GetAscii(host).ToLowerInvariant();
        if (host.Length > 253 || !host.Contains('.') || host.Split('.').Any(label =>
                !Regex.IsMatch(label, "^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant))
            || System.Net.IPAddress.TryParse(host, out _))
            throw new ArgumentException("Geçerli bir domain adı girin.", nameof(value));
        return host;
    }
}

public sealed class TenantResourceNames(ITenantContext context)
{
    public string CacheKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return $"tenant:{context.Tenant.Id:N}:{key}";
    }

    public string StorageKey(params string[] segments)
    {
        if (segments.Length == 0 || segments.Any(segment => string.IsNullOrWhiteSpace(segment)
            || segment is "." or ".." || !Regex.IsMatch(segment, "^[a-zA-Z0-9_-][a-zA-Z0-9_.-]*$", RegexOptions.CultureInvariant)))
            throw new ArgumentException("Dosya yolu yalnız güvenli, ayrı yol bileşenlerinden oluşmalıdır.", nameof(segments));
        return $"tenants/{context.Tenant.Id:N}/{string.Join('/', segments)}";
    }
}
