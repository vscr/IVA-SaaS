using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services;

public class ReservationExpiryService : BackgroundService
{
    private readonly Tenancy.TenantJobDispatcher _dispatcher;
    private readonly ILogger<ReservationExpiryService> _logger;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    public ReservationExpiryService(Tenancy.TenantJobDispatcher dispatcher, ILogger<ReservationExpiryService> logger)
    {
        _dispatcher = dispatcher;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _dispatcher.RunAsync(nameof(ReservationExpiryService), (services, ct) => services.GetRequiredService<ReservationExpiryJob>().RunAsync(ct), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Rezervasyon zaman aşımı kontrolü hatası");
            }

            await Task.Delay(CheckInterval, stoppingToken);
        }
    }

}

public sealed class ReservationExpiryJob(ApplicationDbContext context, ISiteSettingService settingService, Tenancy.TenantAvailabilityCache availability, ILogger<ReservationExpiryJob> _logger, TimeProvider? clock = null)
{
    public async Task RunAsync(CancellationToken ct)
    {

        var settings = await settingService.GetAllAsync();

        int ccMinutes = ParseOrDefault(settings.GetValueOrDefault("reservation_timeout_creditcard_minutes"), 30);
        int btHours = ParseOrDefault(settings.GetValueOrDefault("reservation_timeout_banktransfer_hours"), 2);
        int wuHours = ParseOrDefault(settings.GetValueOrDefault("reservation_timeout_westernunion_hours"), 6);

        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var agencyHours = AgencyApprovalTimeout.Hours(settings);

        var pending = await context.Reservations
            .Where(r => r.Status == ReservationStatus.Pending)
            .ToListAsync(ct);

        int expiredCount = 0;
        foreach (var res in pending)
        {
            // Reload under the allocation lock so an approval, payment or move is observed before expiry.
            var expired = await RoomAllocationLock.RunAsync(context, [res.RoomId], async () =>
            {
                await context.Entry(res).ReloadAsync(ct);
                if (context.Entry(res).State == EntityState.Detached || res.Status != ReservationStatus.Pending)
                    return false;
                if (res.AgencyId == null && res.PaymentMethod == PaymentMethods.PayAtHotel)
                    return false;

                var timeout = res.AgencyId != null ? TimeSpan.FromHours(agencyHours) : res.PaymentMethod switch
                {
                    PaymentMethods.CreditCard => TimeSpan.FromMinutes(ccMinutes),
                    PaymentMethods.BankTransfer => TimeSpan.FromHours(btHours),
                    PaymentMethods.WesternUnion => TimeSpan.FromHours(wuHours),
                    _ => TimeSpan.FromHours(btHours)
                };
                if (now - res.CreatedAt <= timeout || await ReservationExpiryGuard.IsProtectedAsync(context, res, now, ct))
                    return false;

                res.Status = ReservationStatus.Cancelled;
                res.UpdatedAt = now;
                try
                {
                    await context.SaveChangesAsync(ct);
                    return true;
                }
                catch (DbUpdateConcurrencyException)
                {
                    await context.Entry(res).ReloadAsync(ct);
                    return false;
                }
            }, ct);
            if (expired)
            {
                availability.Invalidate(res.RoomId, res.CheckInDate, res.CheckOutDate);
                expiredCount++;
            }
        }

        if (expiredCount > 0)
            _logger.LogInformation("{Count} rezervasyon zaman aşımına uğradığı için iptal edildi.", expiredCount);
    }

    private static int ParseOrDefault(string? value, int fallback)
        => int.TryParse(value, out var result) && result > 0 ? result : fallback;
}
