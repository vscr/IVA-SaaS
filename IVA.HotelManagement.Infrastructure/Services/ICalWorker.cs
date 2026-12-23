using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace IVA.HotelManagement.Infrastructure.Services;

public sealed class ICalWorker(TenantJobDispatcher dispatcher, ILogger<ICalWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> nextRuns = new();

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var seen = new ConcurrentDictionary<Guid, byte>();
        await dispatcher.RunAsync(nameof(ICalWorker), async (services, token) =>
        {
            var id = services.GetRequiredService<ITenantContext>().Tenant.Id;
            seen.TryAdd(id, 0);
            var settings = await services.GetRequiredService<ISiteSettingService>().GetAllAsync();
            if (settings.GetValueOrDefault("module_ical_sync_enabled") != "true"
                || settings.GetValueOrDefault("ical_sync_enabled") != "true")
            {
                nextRuns.TryRemove(id, out _);
                return;
            }
            if (nextRuns.TryGetValue(id, out var next) && next > DateTimeOffset.UtcNow) return;
            var minutes = int.TryParse(settings.GetValueOrDefault("ical_sync_interval_minutes"), out var parsed) && parsed >= 5 ? parsed : 15;
            nextRuns[id] = DateTimeOffset.UtcNow.AddMinutes(Math.Min(minutes, 1440));
            await services.GetRequiredService<ICalSyncService>().SyncNowAsync(token);
        }, ct);
        foreach (var id in nextRuns.Keys.Where(id => !seen.ContainsKey(id)).ToArray()) nextRuns.TryRemove(id, out _);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError("iCal dispatcher failed: {ErrorType}", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
