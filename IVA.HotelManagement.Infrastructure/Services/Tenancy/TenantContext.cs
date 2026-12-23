using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// One instance per request/job scope. No ambient/static state and no default-hotel fallback.
public sealed class TenantContext : ITenantContext
{
    private TenantIdentity? tenant;
    public bool IsResolved => tenant != null;
    public TenantIdentity Tenant => tenant ?? throw new InvalidOperationException("Tenant bağlamı çözülmeden otel verisine erişilemez.");
    public TenantRole? Role { get; private set; }
    public string? UserId { get; private set; }

    internal void Initialize(TenantIdentity identity, string? userId = null, TenantRole? role = null)
    {
        if (IsResolved) throw new InvalidOperationException("Aynı servis kapsamının tenant bağlamı yeniden atanamaz. Yeni kapsam oluşturun.");
        if (identity.Id == Guid.Empty) throw new ArgumentException("Tenant kimliği boş olamaz.", nameof(identity));
        tenant = identity;
        UserId = userId;
        Role = role;
    }
}
