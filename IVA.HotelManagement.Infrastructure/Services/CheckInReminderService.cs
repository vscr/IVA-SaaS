using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace IVA.HotelManagement.Infrastructure.Services;

public class CheckInReminderService : BackgroundService
{
    private readonly TenantJobDispatcher _dispatcher;
    private readonly ILogger<CheckInReminderService> _logger;

    // Her otel KENDİ saat diliminde 09:00'dan sonra, tenant-yerel günde bir kez tetiklenir.
    private static readonly TimeSpan SendAfter = new(9, 0, 0);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(5);

    // Otel başına son tetikleme günü (tenant-yerel). Bellek; yeniden başlatınca sıfırlanır.
    // Çapraz-instance mükerrer gönderim, bildirim outbox'ının idempotency anahtarıyla engellenir.
    private readonly ConcurrentDictionary<Guid, DateOnly> _lastSent = new();

    public CheckInReminderService(TenantJobDispatcher dispatcher, ILogger<CheckInReminderService> logger)
    {
        _dispatcher = dispatcher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Check-in Hatırlatma Servisi başlatıldı.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var seen = new ConcurrentDictionary<Guid, byte>();
                await _dispatcher.RunAsync(nameof(CheckInReminderService), async (services, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var tenant = services.GetRequiredService<ITenantContext>().Tenant;
                    seen.TryAdd(tenant.Id, 0);

                    var localNow = TenantTimeZone.NowIn(tenant.TimeZoneId);
                    var today = DateOnly.FromDateTime(localNow);
                    if (localNow.TimeOfDay < SendAfter) return;
                    if (_lastSent.TryGetValue(tenant.Id, out var sent) && sent >= today) return;

                    // Durably queue the daily reminder; the unique key dedupes across app instances,
                    // and the outbox worker delivers it. Returns false if already queued elsewhere.
                    await EnqueueForLocalTimeAsync(services.GetRequiredService<NotificationOutboxService>(), localNow, ct);
                    _lastSent[tenant.Id] = today;
                }, stoppingToken);

                // Artık aktif olmayan otelleri bellekten düşür.
                foreach (var id in _lastSent.Keys.Where(k => !seen.ContainsKey(k)).ToArray())
                    _lastSent.TryRemove(id, out _);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError("Check-in hatırlatma hatası: {ErrorType}", ex.GetType().Name);
            }

            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }

        _logger.LogInformation("Check-in Hatırlatma Servisi durduruldu.");
    }

    public static Task<bool> EnqueueForLocalTimeAsync(NotificationOutboxService outbox, DateTime localNow, CancellationToken ct = default)
    {
        var day = DateOnly.FromDateTime(localNow);
        return localNow.TimeOfDay < SendAfter ? Task.FromResult(false)
            : outbox.EnqueueAndSaveAsync(NotificationOutboxKind.CheckInReminders, $"checkin:{day:yyyy-MM-dd}", new CheckInReminderPayload(day), ct);
    }
}
