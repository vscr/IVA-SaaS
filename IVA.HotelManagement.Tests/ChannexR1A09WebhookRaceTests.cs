using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("disabled")]
    [InlineData("inactive")]
    [InlineData("module")]
    [InlineData("key")]
    public Task R1A09RealWebhookWorkerRejectsChangeBetweenPrecheckAndRuntime(string mutation) => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(new { data = Array.Empty<object>(),
                meta = new { total = 0, limit = 100 } })) });
        var queue = new ChannexWebhookQueue();
        var scopes = new R1A09WorkerScopes(provider);
        using var worker = new ChannexWebhookWorker(queue, scopes, provider.GetRequiredService<IConfiguration>(),
            NullLogger<ChannexWebhookWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            Assert.True(queue.TryEnqueue(TenantId));
            await scopes.BeforeRuntime.Task.WaitAsync(TimeSpan.FromSeconds(20)); // real worker precheck has accepted
            await R1MutateAsync(provider, mutation);
            var before = await R1BusinessSnapshotAsync(provider);
            handler.Requests.Clear();
            scopes.Release.Set();
            await scopes.Finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(mutation == "disabled" ? 0 : 1, scopes.GuardCalls);
            Assert.Empty(handler.Requests);
            Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        }
        finally { scopes.Release.Set(); await worker.StopAsync(default); }
    });

    private sealed class R1A09WorkerScopes(ServiceProvider inner) : IServiceScopeFactory
    {
        public TaskCompletionSource BeforeRuntime { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RuntimeFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GuardCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        private int guardCalls;
        public int GuardCalls => Volatile.Read(ref guardCalls);
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), this);

        private sealed class Scope(IServiceScope inner, R1A09WorkerScopes owner) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider { get; } = new Services(inner.ServiceProvider, owner);
            public void Dispose()
            {
                inner.Dispose(); owner.Finished.TrySetResult();
                if (owner.BeforeRuntime.Task.IsCompleted) owner.RuntimeFinished.TrySetResult();
            }
            public async ValueTask DisposeAsync()
            {
                if (inner is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync();
                else inner.Dispose();
                owner.Finished.TrySetResult();
                if (owner.BeforeRuntime.Task.IsCompleted) owner.RuntimeFinished.TrySetResult();
            }
        }

        private sealed class Services(IServiceProvider inner, R1A09WorkerScopes owner) : IServiceProvider
        {
            private IOptions<ChannexOptions>? options;
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(IModuleService))
                    return new ModuleService(new SiteSettingService(inner.GetRequiredService<ApplicationDbContext>()));
                if (serviceType == typeof(IOptions<ChannexOptions>))
                    return options ??= Options.Create(inner.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!);
                if (serviceType == typeof(ChannexRuntime))
                {
                    var runtime = R1A09Runtime(inner, ((IOptions<ChannexOptions>)GetService(typeof(IOptions<ChannexOptions>))!).Value,
                        new CountingGuard(Guard(inner), owner));
                    owner.BeforeRuntime.TrySetResult();
                    if (!owner.Release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Worker runtime barrier timed out.");
                    return runtime;
                }
                return inner.GetService(serviceType);
            }
        }

        private sealed class CountingGuard(IChannexRuntimeGuard inner, R1A09WorkerScopes owner) : IChannexRuntimeGuard
        {
            public async Task EnsureActiveAsync(ChannexOptions options, CancellationToken ct)
            {
                Interlocked.Increment(ref owner.guardCalls);
                try { await inner.EnsureActiveAsync(options, ct); }
                finally { owner.GuardCompleted.TrySetResult(); }
            }
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A09GenericModuleFormCannotRaceOrRestoreRevokedChannexGrant() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using (var active = await TenantScopeAsync(provider))
        {
            await using var gate = new ChannexDatabaseLock(active.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await gate.AcquireAsync(default);
            await using var platform = provider.CreateAsyncScope();
            await Assert.ThrowsAsync<ChannexStagingException>(() => platform.ServiceProvider
                .GetRequiredService<TenantCatalogService>()
                .SetModulesAsync(TenantId, "stale-form", [ModuleKeys.ChannelChannex]));
            var unchanged = await platform.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
            Assert.Null(unchanged.PackageName);
            Assert.Contains(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(unchanged.AllowedModulesJson));
        }

        // Remote webhook closure may fail; the authoritative local disable must still commit.
        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.BadRequest)
            { Content = new StringContent("{\"errors\":{\"title\":\"synthetic failure\"}}") });
        await provider.GetRequiredService<ChannexActivationService>().DisableAsync(TenantId);
        await using (var platform = provider.CreateAsyncScope())
            await platform.ServiceProvider.GetRequiredService<TenantCatalogService>()
                .SetModulesAsync(TenantId, "post-disable-form", [ModuleKeys.ChannelChannex]);
        await using var verify = provider.CreateAsyncScope();
        var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
        Assert.False(tenant.ChannexWebhookEnabled);
        Assert.DoesNotContain(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
        Assert.Equal("post-disable-form", tenant.PackageName);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A09PlatformSuspensionCannotCommitWhileGuardedWebhookFeedOwnsLock() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        var inFeed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeResponse = async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/booking_revisions/feed", StringComparison.Ordinal))
            {
                inFeed.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(new { data = Array.Empty<object>(),
                    meta = new { total = 0, limit = 100 } })) };
        };
        await using var webhook = await TenantScopeAsync(provider);
        var options = webhook.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var running = R1A09Runtime(webhook.ServiceProvider, options)
            .ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default);
        try
        {
            await inFeed.Task.WaitAsync(TimeSpan.FromSeconds(15)); // guard passed; feed HTTP is in flight under the lock
            await using (var platform = provider.CreateAsyncScope())
                await Assert.ThrowsAsync<ChannexStagingException>(() => platform.ServiceProvider
                    .GetRequiredService<TenantCatalogService>().SetActiveAsync(TenantId, false));
            await using (var check = provider.CreateAsyncScope())
                Assert.True((await check.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                    .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).IsActive);
        }
        finally { release.TrySetResult(); await running; }
        await using (var platform = provider.CreateAsyncScope())
            await platform.ServiceProvider.GetRequiredService<TenantCatalogService>().SetActiveAsync(TenantId, false);
        await using var final = provider.CreateAsyncScope();
        Assert.False((await final.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).IsActive);
        Assert.Contains(handler.Requests, r => r.Path.StartsWith("booking_revisions/feed?", StringComparison.Ordinal));
    });

    // The worker's first check has accepted the queued tenant and captured options. The platform
    // commits a change before the runtime's lock-protected callback and guard run.
    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A09QueuedWebhookRechecksAfterPrecheckAndRejectsStaleScope() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(new { data = Array.Empty<object>(),
                meta = new { total = 0, limit = 100 } })) });

        foreach (var mutation in new[] { "disabled", "inactive", "module", "key" })
        {
            await R1RestoreAsync(provider);
            await using var queued = await TenantScopeAsync(provider);
            var services = queued.ServiceProvider;
            var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
            await Guard(services).EnsureActiveAsync(options, default); // precheck accepted
            var runtime = R1A09Runtime(services, options);
            await R1MutateAsync(provider, mutation); // separate committed platform update
            var before = await R1BusinessSnapshotAsync(provider);
            handler.Requests.Clear();

            if (mutation == "disabled")
            {
                var callbackCalled = false;
                await runtime.ReceiveBookingWebhookAsync(async ct =>
                {
                    callbackCalled = true;
                    var db = services.GetRequiredService<ApplicationDbContext>();
                    return await db.Tenants.AsNoTracking().Where(t => t.Id == TenantId)
                        .Select(t => t.ChannexWebhookEnabled).SingleAsync(ct);
                }, default);
                Assert.True(callbackCalled);
                Assert.Empty(handler.Requests);
                Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
            }

            // Inactive/module/key mutations still satisfy the worker's callback condition
            // (webhook flag and property match), so the fresh guard must reject them.
            await Assert.ThrowsAsync<ChannexStagingException>(() =>
                runtime.ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default));
            Assert.Empty(handler.Requests);
            Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        }

        await R1RestoreAsync(provider);
        handler.Requests.Clear();
        await using var valid = await TenantScopeAsync(provider);
        var validOptions = valid.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        await R1A09Runtime(valid.ServiceProvider, validOptions)
            .ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default);
        Assert.Contains(handler.Requests, r => r.Path.StartsWith("booking_revisions/feed?", StringComparison.Ordinal));
        Assert.All(handler.Requests, r => Assert.Equal(("staging.channex.io", StagingKey), (r.Host, r.Key)));
        var state = await valid.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannexSyncStates.SingleAsync();
        Assert.NotNull(state.LastFeedPollAt);
    });

    private static ChannexRuntime R1A09Runtime(IServiceProvider services, ChannexOptions options, IChannexRuntimeGuard? guard = null)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var client = services.GetRequiredService<ChannexStagingClient>();
        var sync = new ChannexSyncService(db, client, Options.Create(options));
        var bookings = new ChannexBookingService(db, client, services.GetRequiredService<IDataProtectionProvider>(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), services.GetRequiredService<ITenantContext>()));
        return new ChannexRuntime(db, sync, bookings, client, guard ?? Guard(services));
    }
}
