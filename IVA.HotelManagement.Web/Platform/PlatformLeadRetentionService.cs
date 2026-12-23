using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Platform;

/// <summary>
/// İletişim taleplerinin saklama süresi (KVKK, kullanıcı kararı 04.11.2026: 12 ay). Uygulama içinde günde bir çalışır;
/// ayrı systemd zamanlayıcısı gerekmez. Yalnız çok kiracılı kurulumda (talepler platform geneli) çalışır. Log yalnız silinen
/// sayıyı ve süreyi taşır, kişisel veri taşımaz.
/// </summary>
public sealed class PlatformLeadRetentionService(IServiceScopeFactory scopes, IOptions<TenantHostingOptions> hosting,
    IOptions<PlatformLeadIntakeOptions> options, ILogger<PlatformLeadRetentionService> logger) : BackgroundService
{
    public static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!hosting.Value.EnableMultiTenantHosting) return;
        try
        {
            await Task.Delay(StartDelay, stoppingToken);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try { await RunOnceAsync(scopes, options.Value, logger, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "Platform lead retention run failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public static async Task<int> RunOnceAsync(IServiceScopeFactory scopes, PlatformLeadIntakeOptions options, ILogger logger,
        CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var months = options.EffectiveRetentionMonths;
        var removed = await scope.ServiceProvider.GetRequiredService<PlatformLeadService>().PurgeExpiredAsync(months, ct);
        logger.LogInformation("Platform lead retention removed {Removed} leads older than {Months} months", removed, months);
        return removed;
    }
}
