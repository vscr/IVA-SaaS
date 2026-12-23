using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Platform otel detayındaki Google Vision kartı: anahtarın yalnız son 4 karakteri, kayıt zamanı ve bu ayın okuma sayısı.</summary>
public sealed record TenantVisionStatus(bool Saved, bool Unreadable, string? Ending, DateTime? SavedAtUtc, int MonthUsage, bool PlatformFallback);

/// <summary>
/// Otel bazlı Google Vision API anahtarı (docs/PASSPORT_OCR_VISION.md): yalnız platform yöneticisi girer, test eder, kaldırır.
/// Her işlem o otelin bağlamında çalışır (TenantDemoNoticeService ile aynı kalıp); anahtar otel bazlı şifreli saklanır, hiçbir
/// ekrana, günlüğe ya da adrese yazılmaz. Denetim izi yapılandırılmış günlük satırıdır (aktör, otel; anahtar yok).
/// </summary>
public sealed class TenantVisionKeyService(IServiceScopeFactory scopes, IGoogleVisionApi api, PlatformVisionClient platform,
    ILogger<TenantVisionKeyService> logger, TimeProvider? clock = null)
{
    private DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<TenantVisionStatus> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var store = scope.ServiceProvider.GetRequiredService<TenantVisionKeyStore>();
        var info = await store.GetInfoAsync(ct);
        return new TenantVisionStatus(info.Saved, info.Unreadable, info.Ending, info.SavedAtUtc,
            await store.MonthUsageAsync(UtcNow, ct), platform.IsConfigured);
    }

    public async Task SaveAsync(Guid tenantId, string? apiKey, string actorEmail, CancellationToken ct = default)
    {
        if (VisionApiKey.Validate(apiKey) is { } error) throw new ArgumentException(error);
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        await scope.ServiceProvider.GetRequiredService<TenantVisionKeyStore>().SaveAsync(apiKey!, ct);
        logger.LogInformation("Vision anahtarı güncellendi. TenantId={TenantId}, Actor={Actor}", tenantId, actorEmail);
    }

    public async Task<bool> RemoveAsync(Guid tenantId, string actorEmail, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var removed = await scope.ServiceProvider.GetRequiredService<TenantVisionKeyStore>().RemoveAsync(ct);
        if (removed) logger.LogInformation("Vision anahtarı kaldırıldı. TenantId={TenantId}, Actor={Actor}", tenantId, actorEmail);
        return removed;
    }

    /// <summary>Yazılan (kaydedilmemiş) anahtarı, boşsa kayıtlı anahtarı Google'a sorar. Hiçbir şey kaydetmez.</summary>
    public async Task<VisionKeyCheck> TestAsync(Guid tenantId, string? typedKey, string actorEmail, CancellationToken ct = default)
    {
        string? key;
        string source;
        if (VisionApiKey.Normalize(typedKey) is { } typed)
        {
            if (VisionApiKey.Validate(typed) is { } error) return new VisionKeyCheck(VisionErrorKind.InvalidKey, error);
            key = typed;
            source = "yazılan";
            // Otelin varlığı ve platform bağlamı yine doğrulanır.
            await using var scope = scopes.CreateAsyncScope();
            await BindAsync(scope.ServiceProvider, tenantId, ct);
        }
        else
        {
            await using var scope = scopes.CreateAsyncScope();
            await BindAsync(scope.ServiceProvider, tenantId, ct);
            var store = scope.ServiceProvider.GetRequiredService<TenantVisionKeyStore>();
            var info = await store.GetInfoAsync(ct);
            if (info.Unreadable)
                return new VisionKeyCheck(VisionErrorKind.InvalidKey, "Kayıtlı anahtar okunamadı (sunucu şifreleme anahtarları değişmiş olabilir). Anahtarı yeniden girin.");
            key = await store.GetApiKeyAsync(ct);
            source = "kayıtlı";
            if (key == null) return new VisionKeyCheck(VisionErrorKind.InvalidKey, "Test için API anahtarını yazın ya da önce kaydedin.");
        }

        var result = await api.CheckKeyAsync(key, ct);
        logger.LogInformation("Vision anahtarı test edildi. TenantId={TenantId}, Source={Source}, Result={Result}, Actor={Actor}",
            tenantId, source, result.Kind, actorEmail);
        return result;
    }

    private static async Task BindAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved)
            await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        else if (tenant.Tenant.Id != tenantId)
            throw new InvalidOperationException("Platform işlemi farklı tenant bağlamında çalıştırılamaz.");
    }
}
