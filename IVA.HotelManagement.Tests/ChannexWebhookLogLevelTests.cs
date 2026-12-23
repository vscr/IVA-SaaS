using System.Collections.Concurrent;
using System.Net;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Prova Channex testi (03.11.2026): webhook işçisi bir kez "ChannexStagingException" ile err yazdı, nedeni kayıtta
// yoktu. Kilit meşguliyeti hata değildir; geçici uzak hata warning, kalıcı olan err ve durum/kod kayıtta.
public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task WebhookPullWithTheLockHeldIsNotAnError() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using var holder = await TenantScopeAsync(provider);
        await using var gate = new ChannexDatabaseLock(holder.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        await gate.AcquireAsync(default);

        var entry = Assert.Single(await RunWebhookOnceAsync(provider));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.StartsWith("Channex webhook pull skipped, another Channex operation holds the lock", entry.Message);
        Assert.Empty(handler.Requests);
    });

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(HttpStatusCode.ServiceUnavailable, LogLevel.Warning, "Channex webhook pull deferred to the next poll")]
    [InlineData(HttpStatusCode.Unauthorized, LogLevel.Error, "Channex webhook processing failed")]
    public Task WebhookPullFailureNamesTheChannexStatusAndCode(HttpStatusCode status, LogLevel level, string message) =>
        WithPostgresAsync(async (provider, handler, _) =>
        {
            await SeedAsync(provider);
            handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(status)
                { Content = new StringContent("{\"errors\":{\"code\":\"synthetic_code\",\"title\":\"guest Ada Lovelace\"}}") });

            var entry = Assert.Single(await RunWebhookOnceAsync(provider));
            Assert.Equal(level, entry.Level);
            Assert.StartsWith(message, entry.Message);
            Assert.Contains($"{(int)status}, synthetic_code", entry.Message);
            Assert.DoesNotContain("Ada", entry.Message);
            Assert.DoesNotContain(StagingKey, entry.Message);
        });

    private static async Task<IReadOnlyList<(LogLevel Level, string Message)>> RunWebhookOnceAsync(ServiceProvider provider)
    {
        var logs = new WorkerLog();
        var scopes = new WebhookScopes(provider);
        var queue = new ChannexWebhookQueue();
        using var worker = new ChannexWebhookWorker(queue, scopes, provider.GetRequiredService<IConfiguration>(), logs);
        await worker.StartAsync(default);
        try
        {
            Assert.True(queue.TryEnqueue(TenantId));
            await scopes.Finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { await worker.StopAsync(default); }
        return logs.Entries.ToArray();
    }

    private sealed class WebhookScopes(ServiceProvider inner) : IServiceScopeFactory
    {
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), this);

        private sealed class Scope(IServiceScope inner, WebhookScopes owner) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider { get; } = new Services(inner.ServiceProvider);
            public void Dispose() { inner.Dispose(); owner.Finished.TrySetResult(); }
            public async ValueTask DisposeAsync()
            {
                if (inner is IAsyncDisposable asyncScope) await asyncScope.DisposeAsync(); else inner.Dispose();
                owner.Finished.TrySetResult();
            }
        }

        private sealed class Services(IServiceProvider inner) : IServiceProvider
        {
            private IOptions<ChannexOptions>? options;
            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(IModuleService))
                    return new ModuleService(new SiteSettingService(inner.GetRequiredService<ApplicationDbContext>()));
                if (serviceType == typeof(IOptions<ChannexOptions>))
                    return options ??= Options.Create(inner.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!);
                if (serviceType == typeof(ChannexRuntime))
                    return R1A09Runtime(inner, ((IOptions<ChannexOptions>)GetService(typeof(IOptions<ChannexOptions>))!).Value);
                return inner.GetService(serviceType);
            }
        }
    }

    private sealed class WorkerLog : ILogger<ChannexWebhookWorker>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue((level, formatter(state, exception)));
    }
}
