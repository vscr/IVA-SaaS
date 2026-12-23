using IVA.HotelManagement.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// A scoped facade over the shared cache. Reads, writes and invalidations use the same
// tenant boundary, including compound keys such as user-bound inventory snapshots.
public sealed class TenantMemoryCache(IMemoryCache shared, ITenantContext tenant) : IMemoryCache
{
    private object Key(object key) => (tenant.Tenant.Id, key);

    public bool TryGetValue(object key, out object? value) => shared.TryGetValue(Key(key), out value);
    public ICacheEntry CreateEntry(object key) => shared.CreateEntry(Key(key));
    public void Remove(object key) => shared.Remove(Key(key));

    // The container owns the shared cache; ending a request must not dispose it.
    public void Dispose() { }
}
