using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public sealed record TenantIdentity(Guid Id, string Slug, string Name, string TimeZoneId = "Europe/Istanbul");

public interface ITenantContext
{
    bool IsResolved { get; }
    TenantIdentity Tenant { get; }
    TenantRole? Role { get; }
    string? UserId { get; }
}
