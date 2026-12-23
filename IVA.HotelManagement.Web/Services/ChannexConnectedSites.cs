using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// Kanal Yönetimi "Bağlı siteler" (22.11.2026): Channex'te bu property'ye bağlı ETKİN kanalların okunur adları.
/// Yalnız okuma (tek GET); eşitleme, kuyruk, kilit ve geri okuma akışlarına dokunmaz. Sonuç kiracı + ortam + property
/// başına <see cref="CacheDuration"/> önbellekte tutulur; Channex hatası, zaman aşımı ya da kurulum eksikliğinde null döner
/// (ekran rezervasyonlardan çıkarılan listeye düşer), teknik neden yalnız günlüğe yazılır ve
/// <see cref="FailureCacheDuration"/> boyunca yeniden denenmez. API anahtarı önbelleğe girmez.
/// </summary>
public sealed class ChannexConnectedSites(ChannexStagingClient client, IOptions<ChannexOptions> settings, TenantMemoryCache cache,
    ILogger<ChannexConnectedSites> logger)
{
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FailureCacheDuration = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private sealed record Entry(IReadOnlyList<string>? Sites);

    public async Task<IReadOnlyList<string>?> ReadAsync(CancellationToken ct)
    {
        var options = settings.Value;
        if (string.IsNullOrWhiteSpace(options.ApiKey) || !Guid.TryParse(options.PropertyId, out var property)
            || !Enum.IsDefined(options.Environment))
        {
            logger.LogInformation("Channex connected channel list skipped: {Reason}", "setup_incomplete");
            return null;
        }
        var key = (nameof(ChannexConnectedSites), options.Environment, property.ToString("D"));
        if (cache.TryGetValue<Entry>(key, out var cached) && cached != null) return cached.Sites;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        IReadOnlyList<string>? sites = null;
        try
        {
            var channels = await client.GetPropertyChannelsAsync(options.Environment, options.ApiKey, property.ToString("D"), timeout.Token);
            sites = ChannelSiteNames.Order(channels.Where(c => c.IsActive).Select(c => ChannelSiteNames.ConnectedSite(c.Code)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Channex connected channel list unavailable: {Reason}", "timeout");
        }
        catch (ChannexStagingException ex)
        {
            // Yalnız HTTP durumu ve doğrulanmış Channex hata kodu; uzak gövde ve anahtar günlüğe girmez.
            logger.LogWarning("Channex connected channel list unavailable: {Reason} {Status} {Code}", "channex_error", ex.HttpStatus, ex.Code);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Channex connected channel list unavailable: {Reason}", ex.GetType().Name);
        }
        cache.Set(key, new Entry(sites), sites == null ? FailureCacheDuration : CacheDuration);
        return sites;
    }
}
