using System.Collections.Concurrent;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

public sealed class GoogleSheetsSyncWorker(TenantJobDispatcher dispatcher, ILogger<GoogleSheetsSyncWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, DateTime> next = new();
    public Task RunOnceAsync(CancellationToken ct = default) => dispatcher.RunAsync(GoogleSheetsSyncService.Job, async (sp, token) =>
    {
        var id = sp.GetRequiredService<ITenantContext>().Tenant.Id;
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (next.TryGetValue(id, out var due) && now < due) return;
        var settings = await sp.GetRequiredService<ISiteSettingService>().GetAllAsync();
        var minutes = int.TryParse(settings.GetValueOrDefault(GoogleSheetsSettingKeys.SyncIntervalMinutes), out var m) && m >= 5 ? m : 15;
        next[id] = now.AddMinutes(minutes);
        await sp.GetRequiredService<GoogleSheetsSyncService>().RunAsync(false, token);
    }, ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogWarning("Sheets döngüsü başarısız. ErrorType={ErrorType}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
