using System.Globalization;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// Platform otel detayındaki döviz kuru kartı: anahtarın yalnız son 4 karakteri ve kayıt zamanı, otelde saklanan güncel kurlar
/// (USD/EUR/SAR ve son güncelleme) ve otelde eski panelden kalmış düz metin anahtar olup olmadığı (değeri değil).
/// </summary>
public sealed record TenantExchangeRateStatus(bool Saved, bool Unreadable, string? Ending, DateTime? SavedAtUtc,
    GuestExchangeRates Stored, bool LegacyKeyPresent);

/// <summary>"Bağlantıyı test et" sonucu: kısa Türkçe ileti; anahtarı içermez.</summary>
public sealed record ExchangeRateKeyCheck(bool Ok, string Message);

/// <summary>
/// Otel bazlı ExchangeRate-API anahtarı (docs/EXCHANGE_RATES_PLATFORM.md): yalnız platform yöneticisi otel detayından girer, test
/// eder, kaldırır (PlatformController, [PlatformOwner] + antiforgery). Google Vision kartıyla aynı kalıp (TenantVisionKeyService):
/// her işlem o otelin bağlamında çalışır, anahtar otel bazlı şifreli saklanır, hiçbir ekrana, günlüğe ya da adrese yazılmaz.
/// Denetim izi yapılandırılmış günlük satırıdır (aktör, otel; anahtar yok). Kaydetten sonra o otelin kurları bir kez hemen
/// yenilenir; sonra ExchangeRateRefreshWorker saatte bir yeniler.
/// </summary>
public sealed class TenantExchangeRateKeyService(IServiceScopeFactory scopes, GuestExchangeRateCache rates,
    ILogger<TenantExchangeRateKeyService> logger)
{
    public async Task<TenantExchangeRateStatus> GetStatusAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var store = scope.ServiceProvider.GetRequiredService<TenantExchangeRateKeyStore>();
        var info = await store.GetInfoAsync(ct);
        var settings = await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetAllAsync();
        return new TenantExchangeRateStatus(info.Saved, info.Unreadable, info.Ending, info.SavedAtUtc,
            GuestExchangeRateCache.StoredRates(settings), !info.Saved && await store.HasLegacyKeyAsync(ct));
    }

    /// <summary>Anahtarı kaydeder ve o otelin kurlarını hemen bir kez yeniler. Dönen ileti kayıt + kur sonucudur (anahtarsız).</summary>
    public async Task<string> SaveAsync(Guid tenantId, string? apiKey, string actorEmail, CancellationToken ct = default)
    {
        if (ExchangeRateApiKey.Validate(apiKey) is { } error) throw new ArgumentException(error);
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        await scope.ServiceProvider.GetRequiredService<TenantExchangeRateKeyStore>().SaveAsync(apiKey!, ct);
        logger.LogInformation("Döviz kuru API anahtarı güncellendi. TenantId={TenantId}, Actor={Actor}", tenantId, actorEmail);

        var refresh = await ExchangeRateRefreshWorker.RefreshTenantAsync(scope.ServiceProvider,
            key => rates.FetchAsync(key, TimeSpan.FromSeconds(10), ct), ct);
        if (refresh.Outcome == ExchangeRateRefreshOutcome.Refreshed)
            return $"Döviz kuru API anahtarı kaydedildi. Kurlar güncellendi: 1 ₺ = {refresh.Fetch!.Rates.Usd.ToString("0.0000", CultureInfo.InvariantCulture)} USD.";
        logger.LogWarning("Döviz kurları kayıttan sonra alınamadı. TenantId={TenantId}, ErrorType={ErrorType}", tenantId, refresh.Fetch?.ErrorType);
        return "Döviz kuru API anahtarı kaydedildi, ancak kurlar şimdi alınamadı: " + Describe(refresh.Fetch?.ErrorType)
            + " Saatlik güncelleme yeniden dener.";
    }

    public async Task<bool> RemoveAsync(Guid tenantId, string actorEmail, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var removed = await scope.ServiceProvider.GetRequiredService<TenantExchangeRateKeyStore>().RemoveAsync(ct);
        if (removed) logger.LogInformation("Döviz kuru API anahtarı kaldırıldı. TenantId={TenantId}, Actor={Actor}", tenantId, actorEmail);
        return removed;
    }

    /// <summary>Yazılan (kaydedilmemiş) anahtarı, boşsa otelin kayıtlı anahtarını sağlayıcıya sorar. Hiçbir şey kaydetmez.</summary>
    public async Task<ExchangeRateKeyCheck> TestAsync(Guid tenantId, string? typedKey, string actorEmail, CancellationToken ct = default)
    {
        string key;
        string source;
        await using (var scope = scopes.CreateAsyncScope())
        {
            // Otelin varlığı ve platform bağlamı yazılan anahtarda da doğrulanır.
            await BindAsync(scope.ServiceProvider, tenantId, ct);
            if (ExchangeRateApiKey.Normalize(typedKey) is { } typed)
            {
                if (ExchangeRateApiKey.Validate(typed) is { } error) return new(false, error);
                key = typed;
                source = "yazılan";
            }
            else
            {
                var store = scope.ServiceProvider.GetRequiredService<TenantExchangeRateKeyStore>();
                var info = await store.GetInfoAsync(ct);
                if (info.Unreadable)
                    return new(false, "Kayıtlı anahtar okunamadı (sunucu şifreleme anahtarları değişmiş olabilir). Anahtarı yeniden girin.");
                if (await store.GetApiKeyAsync(ct) is not { } saved) return new(false, "Test için API anahtarını yazın ya da önce kaydedin.");
                key = saved;
                source = "kayıtlı";
            }
        }

        var fetch = await rates.FetchAsync(key, TimeSpan.FromSeconds(10), ct);
        logger.LogInformation("Döviz kuru API anahtarı test edildi. TenantId={TenantId}, Source={Source}, Result={Result}, Actor={Actor}",
            tenantId, source, fetch.Ok ? "ok" : fetch.ErrorType, actorEmail);
        return fetch.Ok
            ? new(true, $"Bağlantı başarılı: 1 ₺ = {fetch.Rates.Usd.ToString("0.0000", CultureInfo.InvariantCulture)} USD.")
            : new(false, Describe(fetch.ErrorType));
    }

    /// <summary>Sağlayıcı hata türünün Türkçe açıklaması (serbest metin ya da anahtar içermez).</summary>
    public static string Describe(string? errorType) => errorType switch
    {
        "invalid-key" => "Anahtar geçersiz. ExchangeRate-API panelindeki anahtarı yeniden kopyalayın.",
        "inactive-account" => "ExchangeRate-API hesabı etkin değil (e-posta doğrulaması bekliyor olabilir).",
        "quota-reached" => "ExchangeRate-API aylık istek kotası doldu. Paketi yükseltin ya da ay başını bekleyin.",
        "unavailable" => "ExchangeRate-API'ye ulaşılamadı. Biraz sonra yeniden deneyin.",
        _ => "ExchangeRate-API beklenmeyen bir yanıt verdi. Biraz sonra yeniden deneyin."
    };

    private static async Task BindAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved)
            await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        else if (tenant.Tenant.Id != tenantId)
            throw new InvalidOperationException("Platform işlemi farklı tenant bağlamında çalıştırılamaz.");
    }
}
