using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace IVA.HotelManagement.Web.Services;

/// <summary>No module cache, tracked tenant or scoped IOptions is authoritative here. Read committed
/// tenant state and decrypted settings again under the caller's lock, then reject stale scopes.</summary>
public sealed class ChannexRuntimeGuard(ApplicationDbContext db, TenantIntegrationStore store,
    IConfiguration configuration, ITenantContext context) : IChannexRuntimeGuard
{
    public async Task EnsureActiveAsync(ChannexOptions scopedOptions, CancellationToken ct)
    {
        if (!context.IsResolved || db.CurrentTenantId == Guid.Empty || context.Tenant.Id != db.CurrentTenantId)
            throw new ChannexStagingException("Channex tenant bağlamı geçersiz; işlem başlatılmadı.");

        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Id == db.CurrentTenantId, ct);
        if (tenant?.IsActive != true
            || !ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex)
            || !tenant.ChannexWebhookEnabled)
            throw new ChannexStagingException("Channex platform tarafından etkinleştirilmedi veya kurulum tamamlanmadı; işlem başlatılmadı.");

        // ResolveChannexOptions performs an AsNoTracking DB read and fails closed on corrupt ciphertext.
        // Its existing tenant-specific / single-hotel configuration fallback is retained.
        var current = store.ResolveChannexOptions(configuration, context);
        if (!ChannexActivation.IsRuntimeActive(true, true, current)
            || !Guid.TryParse(tenant.ChannexWebhookPropertyId, out var activatedProperty)
            || !Guid.TryParse(current.PropertyId, out var currentProperty)
            || activatedProperty != currentProperty)
            throw new ChannexStagingException("Channex bağlantısı geçersiz veya güncel tesis için aktivasyon tamamlanmadı; işlem başlatılmadı.");

        if (!Guid.TryParse(scopedOptions.PropertyId, out var scopedProperty) || scopedProperty != currentProperty
            || scopedOptions.Environment != current.Environment
            || !string.Equals(scopedOptions.ApiKey, current.ApiKey, StringComparison.Ordinal)
            || !string.Equals(scopedOptions.WebhookSecret, current.WebhookSecret, StringComparison.Ordinal)
            || !string.Equals(scopedOptions.TimeZoneId, current.TimeZoneId, StringComparison.Ordinal)
            || scopedOptions.HorizonDays != current.HorizonDays)
            throw new ChannexStagingException("Channex bağlantı ayarları bu sırada değişti; eski bilgilerle işlem yapılmadı. Sayfayı yenileyip tekrar deneyin.");

        current.Validate();
    }
}
