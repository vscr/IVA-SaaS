using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Explicit compatibility boundary for existing single-hotel installations during migration.
// Never use this as a fallback for an unknown host in the future multi-tenant HTTP pipeline.
public static class SingleTenantCompatibility
{
    public static readonly Guid TenantId = Guid.Parse("00000000-0000-4000-8000-000000000001");
    public static TenantContext CreateContext()
    {
        var context = new TenantContext();
        context.Initialize(new TenantIdentity(TenantId, "legacy-hotel", "Mevcut otel"));
        return context;
    }
}
