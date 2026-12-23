using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed class ChannexWorker(IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantJobDispatcher dispatcher, ILogger<ChannexWorker> logger) : BackgroundService
{
    // Kurulumu tamamlanmamış oteller (oda tipi yok ya da hiçbiri eşlenmemiş) her dakika Error yazmasın: durum değişince
    // bir kez, sonra saatte bir Warning. Panel bu durumu kurulum adımlarında zaten gösterir.
    private readonly ChannexSetupNoticeThrottle setupNotices = new(TimeSpan.FromHours(1));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dispatcher.RunAsync(nameof(ChannexWorker), async (services, ct) =>
                {
                    // Per-tenant decision only — there is no global deployment switch. Sync runs only when the
                    // platform-granted module is on AND the platform activation succeeded for this tenant.
                    var moduleEnabled = await services.GetRequiredService<IModuleService>()
                        .IsEnabledAsync(ModuleKeys.ChannelChannex);
                    if (!moduleEnabled) return;
                    var options = services.GetRequiredService<IOptions<ChannexOptions>>().Value;
                    var tenantId = services.GetRequiredService<ITenantContext>().Tenant.Id;
                    var webhookEnabled = await services.GetRequiredService<ApplicationDbContext>().Tenants.AsNoTracking()
                        .Where(t => t.Id == tenantId).Select(t => t.ChannexWebhookEnabled).SingleOrDefaultAsync(ct);
                    if (!ChannexActivation.IsRuntimeActive(moduleEnabled, webhookEnabled, options)) return;
                    try
                    {
                        await services.GetRequiredService<ChannexRuntime>().RunAsync(ct);
                        setupNotices.Clear(tenantId);
                    }
                    // A webhook pull or panel action holds the lock; the next minute runs again. Not an error.
                    catch (ChannexStagingException ex) when (ex.IsLockBusy)
                    {
                        logger.LogInformation("Channex cycle skipped, another Channex operation holds the lock: {TenantId}", tenantId);
                    }
                    catch (ChannexStagingException ex) when (ex.IsSetupIncomplete)
                    {
                        if (setupNotices.ShouldLog(tenantId, ex.Message, DateTime.UtcNow))
                            logger.LogWarning("Channex cycle waiting for room type setup: {TenantId}, {Reason}", tenantId, ex.Message);
                    }
                    // Channex geç yanıt verdi (HttpClient zaman aşımı); kuyruk kalıcı, sonraki dakika yeniden dener.
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        // RunAsync already recorded the failure; the outage notice controls repeated logs.
                    }
                }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // Do not log request bodies, booking payloads, or credentials.
                logger.LogError("Channex döngüsü başarısız: {Reason}", ex is ChannexStagingException ? ex.Message : ex.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}

/// <summary>Otel başına kurulum uyarısı seyreltmesi: mesaj değişince hemen, aynı mesaj aralık dolunca yeniden.</summary>
public sealed class ChannexSetupNoticeThrottle(TimeSpan interval)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (string Message, DateTime LoggedAt)> last = new();

    public bool ShouldLog(Guid tenantId, string message, DateTime nowUtc)
    {
        if (last.TryGetValue(tenantId, out var previous) && previous.Message == message && nowUtc - previous.LoggedAt < interval)
            return false;
        last[tenantId] = (message, nowUtc);
        return true;
    }

    public void Clear(Guid tenantId) => last.TryRemove(tenantId, out _);
}
