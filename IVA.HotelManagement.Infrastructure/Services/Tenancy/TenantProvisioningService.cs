using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Seeds a single tenant's own default data (site settings, translations) inside that tenant's scope,
// so a newly provisioned hotel is not empty before its Setup. Idempotent; safe to run repeatedly.
public sealed class TenantProvisioningService(IServiceScopeFactory scopes)
{
    public async Task SeedDefaultsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        // Trusted platform activation can seed a draft before exposing its host. This is not a public
        // request/job entry point. Tenant-owned rows still pass the normal write guard.
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        await DbSeeder.SeedTenantDefaultsAsync(db);
        if (transaction != null) await transaction.CommitAsync(ct);
    }
}
