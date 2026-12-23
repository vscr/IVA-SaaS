using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Web.Services;

/// <summary>One short-lived manual result per tenant, user, environment and property. No credentials or raw JSON.</summary>
public sealed class ChannexReadbackDetailsCache(TenantMemoryCache cache)
{
    public void Store(string? userId, ChannexReadbackDetails details)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        cache.Set(Key(userId, details.Environment, details.PropertyId), details, TimeSpan.FromMinutes(20));
    }

    public ChannexReadbackDetails? Get(string? userId, ChannexEnvironment environment, string propertyId, DateTime? checkedAt)
    {
        if (string.IsNullOrWhiteSpace(userId) || checkedAt == null || !Guid.TryParse(propertyId, out var property)) return null;
        if (!cache.TryGetValue<ChannexReadbackDetails>(Key(userId, environment, property.ToString("D")), out var details)
            || details == null || details.CheckedAt.Ticks / 10 != checkedAt.Value.Ticks / 10) return null;
        // PostgreSQL timestamps have microsecond precision. A newer worker check must not display this older report.
        return details;
    }

    private static object Key(string userId, ChannexEnvironment environment, string propertyId) =>
        (nameof(ChannexReadbackDetailsCache), userId, environment, Guid.Parse(propertyId).ToString("D"));
}
