using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Notifications;

// Delivers queued notifications for every active tenant through the dispatcher (own scope +
// distributed lock), so one instance processes a tenant's outbox at a time.
public sealed class NotificationOutboxWorker(TenantJobDispatcher dispatcher, ILogger<NotificationOutboxWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await dispatcher.RunAsync(nameof(NotificationOutboxWorker), async (services, ct) =>
                    await services.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(ct), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Bildirim outbox döngüsü başarısız: {ErrorType}", ex.GetType().Name);
            }

            try { await Task.Delay(Poll, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
