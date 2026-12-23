using System.Collections.Concurrent;
using System.Threading.Channels;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Coalesces authenticated webhook wake-ups. The durable booking revision feed remains
/// authoritative, so process restarts are recovered by the regular polling worker.</summary>
public sealed class ChannexWebhookQueue
{
    private readonly Channel<Guid> channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(1024)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
        AllowSynchronousContinuations = false
    });
    private readonly ConcurrentDictionary<Guid, byte> pending = new();

    public int PendingCount => pending.Count;

    public bool TryEnqueue(Guid tenantId)
    {
        if (tenantId == Guid.Empty || !pending.TryAdd(tenantId, 0)) return false;
        if (channel.Writer.TryWrite(tenantId)) return true;
        pending.TryRemove(tenantId, out _);
        return false;
    }

    internal async IAsyncEnumerable<Guid> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var tenantId in channel.Reader.ReadAllAsync(ct))
        {
            // Remove before execution so a notification arriving during a pull schedules one more pass.
            pending.TryRemove(tenantId, out _);
            yield return tenantId;
        }
    }
}

public sealed class ChannexWebhookWorker(
    ChannexWebhookQueue queue,
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<ChannexWebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var tenantId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
                if (configuration.GetValue("Tenancy:EnableMultiTenantHosting", false))
                    await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenantId, stoppingToken);
                else if (!tenant.IsResolved || tenant.Tenant.Id != tenantId || tenantId != SingleTenantCompatibility.TenantId)
                    throw new InvalidOperationException("Webhook tenant bağlamı geçersiz.");

                var moduleEnabled = await scope.ServiceProvider.GetRequiredService<IModuleService>()
                    .IsEnabledAsync(ModuleKeys.ChannelChannex);
                var options = scope.ServiceProvider.GetRequiredService<IOptions<ChannexOptions>>().Value;
                var db = scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Data.ApplicationDbContext>();
                var activation = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
                    .Select(t => new { t.ChannexWebhookEnabled, t.ChannexWebhookPropertyId }).SingleOrDefaultAsync(stoppingToken);
                // Per-tenant activation only (no global deployment switch, no separate connection toggle).
                if (!moduleEnabled
                    || !ChannexActivation.IsRuntimeActive(moduleEnabled, activation?.ChannexWebhookEnabled == true, options)
                    || !string.Equals(activation!.ChannexWebhookPropertyId, options.PropertyId, StringComparison.OrdinalIgnoreCase))
                    continue;

                await scope.ServiceProvider.GetRequiredService<ChannexRuntime>()
                    .ReceiveBookingWebhookAsync(async lockedCt =>
                    {
                        // Re-read only after ChannexRuntime owns the tenant advisory lock. A platform
                        // disable that completed while this item was waiting must win.
                        var current = await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
                            .Select(t => new { t.ChannexWebhookEnabled, t.ChannexWebhookPropertyId })
                            .SingleOrDefaultAsync(lockedCt);
                        return current?.ChannexWebhookEnabled == true
                            && string.Equals(current.ChannexWebhookPropertyId, options.PropertyId,
                                StringComparison.OrdinalIgnoreCase);
                    }, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            // The wake-up only speeds up the pull: the lock holder or the next minute's ChannexWorker reads the same
            // revisions, and a feed that stays unread for 25 minutes raises its own panel issue.
            catch (ChannexStagingException ex) when (ex.IsLockBusy)
            {
                logger.LogInformation("Channex webhook pull skipped, another Channex operation holds the lock: {TenantId}", tenantId);
            }
            catch (ChannexStagingException ex) when (ex.IsTransientRemote)
            {
                logger.LogWarning("Channex webhook pull deferred to the next poll: {TenantId}, {HttpStatus}, {ChannexCode}",
                    tenantId, ex.HttpStatus, ex.Code);
            }
            catch (Exception ex)
            {
                // Never log webhook headers, payloads or integration credentials; status and code are validated.
                var channex = ex as ChannexStagingException;
                logger.LogError("Channex webhook processing failed: {TenantId}, {ErrorType}, {HttpStatus}, {ChannexCode}",
                    tenantId, ex.GetType().Name, channex?.HttpStatus, channex?.Code);
            }
        }
    }
}
