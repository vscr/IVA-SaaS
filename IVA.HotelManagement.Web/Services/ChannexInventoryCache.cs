using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Short-lived, user-bound inventory snapshots. API credentials are never cached.</summary>
public sealed class ChannexInventoryCache(TenantMemoryCache cache)
{
    public string Store(string userId, ChannexInventory inventory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        var token = Guid.NewGuid().ToString("N");
        cache.Set((nameof(ChannexInventoryCache), userId, token), inventory, TimeSpan.FromMinutes(20));
        return token;
    }

    public ChannexInventory? Get(string userId, string? token) =>
        !string.IsNullOrWhiteSpace(userId) && !string.IsNullOrWhiteSpace(token) &&
        cache.TryGetValue<ChannexInventory>((nameof(ChannexInventoryCache), userId, token), out var value) ? value : null;
}
