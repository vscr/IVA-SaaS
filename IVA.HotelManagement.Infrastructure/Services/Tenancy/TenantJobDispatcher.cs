using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Trusted hosted-service entry point. Never accepts a tenant id from a request.
public sealed class TenantJobDispatcher(
    IServiceScopeFactory scopes, IConfiguration configuration, ILogger<TenantJobDispatcher> logger)
{
    public async Task RunAsync(string job, Func<IServiceProvider, CancellationToken, Task> execute, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!configuration.GetValue("Tenancy:EnableMultiTenantHosting", false))
        {
            await using var scope = scopes.CreateAsyncScope();
            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            if (!tenant.IsResolved || tenant.Tenant.Id != SingleTenantCompatibility.TenantId)
                throw new InvalidOperationException("Tek otel job bağlamı geçersiz.");
            await RunLockedAsync(job, scope.ServiceProvider, execute, ct);
            return;
        }

        List<Guid> ids;
        await using (var catalogScope = scopes.CreateAsyncScope())
            ids = await catalogScope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants
                .AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct);

        // Bounded per-process concurrency; every tenant still owns its scope/connection and distributed
        // job lock. Default preserves serial operation until the deployment has measured its pool budget.
        var concurrency = configuration.GetValue("Tenancy:Jobs:MaxConcurrency", 1);
        var timeoutSeconds = configuration.GetValue("Tenancy:Jobs:TenantTimeoutSeconds", 300);
        if (concurrency is < 1 or > 16 || timeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException("Tenant job concurrency must be 1..16 and timeout 1..3600 seconds.");

        await Parallel.ForEachAsync(ids, new ParallelOptions
        {
            MaxDegreeOfParallelism = concurrency, CancellationToken = ct
        }, async (id, stoppingToken) =>
        {
            stoppingToken.ThrowIfCancellationRequested();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            budget.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                // Recheck active status, then resolve business services in this same scope.
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(id, budget.Token);
                using var logScope = logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = id, ["Job"] = job });
                await RunLockedAsync(job, scope.ServiceProvider, execute, budget.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (budget.IsCancellationRequested)
            {
                // Cancellation is cooperative: never detach work or release its scope/lock while it runs.
                logger.LogWarning("Tenant job timed out: {Job}, {TenantId}", job, id);
            }
            catch (Exception ex)
            {
                // A failed hotel must not prevent the remaining hotels from running.
                // Exception bodies can contain provider secrets; log the type, and the message only for
                // ChannexStagingException: it is built in code (HTTP status, validated Channex code, room type/room
                // code) and never carries a remote body, key or guest data.
                logger.LogError("Tenant job failed: {Job}, {TenantId}, {ErrorType}, {Reason}", job, id, ex.GetType().Name,
                    ex is IVA.HotelManagement.Infrastructure.Services.Channels.ChannexStagingException channex ? channex.Message : null);
            }
        });
    }

    // Aynı (görev, otel) çiftinin birden çok uygulama örneğinde eşzamanlı çalışmasını engeller.
    // Relational olmayan sağlayıcıda (testler/InMemory) çapraz-örnek çekişme olmadığından kilit atlanır.
    private async Task RunLockedAsync(string job, IServiceProvider services, Func<IServiceProvider, CancellationToken, Task> execute, CancellationToken ct)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        if (!db.Database.IsRelational())
        {
            await execute(services, ct);
            return;
        }

        await using var jobLock = new TenantJobLock(db);
        if (!await jobLock.TryAcquireAsync(job, ct))
        {
            // Başka bir örnek/döngü bu oteli çalıştırıyor; bu turu atla.
            logger.LogDebug("Tenant job already running elsewhere: {Job}", job);
            return;
        }
        await execute(services, ct);
    }
}
