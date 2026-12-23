using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// Bir yenileme turunun özeti: kurları yazılan, anahtarı olmadığı için atlanan, kurları zaten taze olan ve kuru alınamayan otel
/// sayısı; sağlayıcıya giden çağrı sayısı.
/// </summary>
public sealed record ExchangeRateRefreshSummary(int Refreshed, int Skipped, int Fresh, int Failed, int ProviderCalls);

public enum ExchangeRateRefreshOutcome { NoKey, Fresh, Refreshed, Failed }

/// <summary>Tek otelin yenileme sonucu; <see cref="Fetch"/> yalnız sağlayıcıya gidildiyse dolu.</summary>
public sealed record TenantExchangeRateRefresh(ExchangeRateRefreshOutcome Outcome, ExchangeRateFetch? Fetch);

/// <summary>
/// Saatlik döviz kuru yenileme (docs/EXCHANGE_RATES_PLATFORM.md). Her etkin otel için o otelin kendi ExchangeRate-API anahtarıyla
/// (platform yöneticisinin otel detayında girdiği, otel bazlı şifreli) sağlayıcıya gidilir ve sonuç o otelin
/// <c>exchange_rate_usd/eur/sar/updated_at</c> ayarlarına yazılır. Bu ayarları USD/EUR kartla ödeme (kur işlem başında sabitlenir),
/// raporlardaki USD karşılığı ve misafir sitesindeki yaklaşık döviz gösterimi okur. Anahtarı olmayan otel atlanır (son kurları
/// kalır); çağrı başarısızsa o otelin son kurları korunur. Ücretsiz paket (~1.500 istek/ay) için otel başına saatte en çok bir çağrı
/// (~720/ay): kurları <see cref="MinAge"/>'den yeni olan otel (uygulama yeniden başladı, platform az önce kaydetti) bu turda
/// atlanır; aynı anahtar birden çok otelde kayıtlıysa turda bir kez sorulur. Anahtar ve sağlayıcı yanıtı günlüğe yazılmaz.
/// </summary>
public sealed class ExchangeRateRefreshWorker(TenantJobDispatcher dispatcher, GuestExchangeRateCache rates,
    ILogger<ExchangeRateRefreshWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    /// <summary>Kurları bundan yeni olan otel için sağlayıcıya gidilmez (saatlik tur kaymasın diye bir saatten biraz kısa).</summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromMinutes(50);
    public static readonly TimeSpan ProviderDeadline = TimeSpan.FromSeconds(15);

    /// <summary>Bir yenileme turu: her otel kendi anahtarıyla; anahtarı olmayan otel atlanır.</summary>
    public async Task<ExchangeRateRefreshSummary> RunOnceAsync(CancellationToken ct)
    {
        // Tur içinde aynı anahtar bir kez sorulur (anahtarın kendisi değil özeti tutulur).
        var calls = new ConcurrentDictionary<string, Lazy<Task<ExchangeRateFetch>>>();
        int refreshed = 0, skipped = 0, fresh = 0, failed = 0, providerCalls = 0;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        await dispatcher.RunAsync(nameof(ExchangeRateRefreshWorker), async (services, token) =>
        {
            var result = await RefreshTenantAsync(services, key => calls.GetOrAdd(Hash(key), _ => new Lazy<Task<ExchangeRateFetch>>(() =>
            {
                Interlocked.Increment(ref providerCalls);
                return rates.FetchAsync(key, ProviderDeadline, ct);
            })).Value, token, freshAfter: now - MinAge);
            switch (result.Outcome)
            {
                case ExchangeRateRefreshOutcome.NoKey: Interlocked.Increment(ref skipped); break;
                case ExchangeRateRefreshOutcome.Fresh: Interlocked.Increment(ref fresh); break;
                case ExchangeRateRefreshOutcome.Refreshed: Interlocked.Increment(ref refreshed); break;
                default:
                    Interlocked.Increment(ref failed);
                    logger.LogWarning("Döviz kurları alınamadı: {ErrorType}. Otelin son kurları korunuyor.", result.Fetch?.ErrorType);
                    break;
            }
        }, ct);
        var summary = new ExchangeRateRefreshSummary(refreshed, skipped, fresh, failed, providerCalls);
        if (refreshed + failed > 0)
            logger.LogInformation("Döviz kurları güncellendi. Refreshed={Refreshed}, Skipped={Skipped}, Failed={Failed}, ProviderCalls={Calls}",
                summary.Refreshed, summary.Skipped, summary.Failed, summary.ProviderCalls);
        return summary;
    }

    /// <summary>
    /// Bağlamı çözülmüş tek otelin kurlarını yeniler. Otelin anahtarı yoksa (ya da okunamıyorsa) hiçbir şey yazılmaz. Kurları
    /// <paramref name="freshAfter"/>'dan yeniyse sağlayıcıya gidilmez. Başarısız çağrıda ayarlar yazılmaz. Platform kartındaki
    /// "Kaydet" de bunu kullanır (taze sınırı olmadan).
    /// </summary>
    public static async Task<TenantExchangeRateRefresh> RefreshTenantAsync(IServiceProvider tenantServices,
        Func<string, Task<ExchangeRateFetch>> fetch, CancellationToken ct, DateTimeOffset? freshAfter = null)
    {
        var key = await tenantServices.GetRequiredService<ITenantExchangeRateKey>().GetApiKeyAsync(ct);
        if (key == null) return new(ExchangeRateRefreshOutcome.NoKey, null);
        var settings = tenantServices.GetRequiredService<ISiteSettingService>();
        if (freshAfter is { } limit
            && DateTimeOffset.TryParse(await settings.GetValueAsync("exchange_rate_updated_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var updatedAt)
            && updatedAt > limit)
            return new(ExchangeRateRefreshOutcome.Fresh, null);
        var result = await fetch(key);
        if (!result.Ok) return new(ExchangeRateRefreshOutcome.Failed, result);
        await settings.SetValueAsync("exchange_rate_usd", result.Rates.Usd.ToString("F6", CultureInfo.InvariantCulture));
        await settings.SetValueAsync("exchange_rate_sar", result.Rates.Sar.ToString("F6", CultureInfo.InvariantCulture));
        await settings.SetValueAsync("exchange_rate_eur", result.Rates.Eur.ToString("F6", CultureInfo.InvariantCulture));
        await settings.SetValueAsync("exchange_rate_updated_at", result.Rates.UpdatedAt);
        return new(ExchangeRateRefreshOutcome.Refreshed, result);
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError("Döviz kuru yenileme başarısız: {ErrorType}", ex.GetType().Name); }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
