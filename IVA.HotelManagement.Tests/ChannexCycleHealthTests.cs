using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [Fact]
    public void OutageRequiresAFailedCycleAndThirtyMinutesWithoutSuccess()
    {
        var now = DateTime.UtcNow;
        var recent = now.AddMinutes(-29);
        var old = now.AddMinutes(-30);
        Assert.Null(ChannexCycleHealth.GetOutage(old, old, null, now));
        Assert.Null(ChannexCycleHealth.GetOutage(recent, old, "Failed", now));
        Assert.Null(ChannexCycleHealth.GetOutage(null, recent, "Failed", now));
        Assert.Equal(new ChannexOutage(old, "Failed"), ChannexCycleHealth.GetOutage(null, old, "Failed", now));
        Assert.Equal(new ChannexOutage(old, "Failed"), ChannexCycleHealth.GetOutage(old, recent, "Failed", now));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task Feed401And403PersistTheOutageThrottleAndShowItOnBothPanels() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var lastSuccess = await SeedIdleCycleAsync(scope.ServiceProvider);
        db.ChannelConnections.Add(new ChannelConnection
        {
            ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Inactive environment",
            ApiBaseUrl = ChannexStagingClient.ProductionBaseUrl, LastSuccessfulSyncAt = lastSuccess,
            LastError = "Error in the other environment", Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Hotel" }]
        });
        await db.SaveChangesAsync();
        var remoteStatus = HttpStatusCode.Unauthorized;
        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(remoteStatus == HttpStatusCode.OK
            ? EmptyHealthFeed() : new HttpResponseMessage(remoteStatus));
        var logger = new CycleLog();

        Assert.Equal(ChannexCycleHealth.ApiKeyError, await ObservedRuntime(scope.ServiceProvider, logger).RunAsync(default));
        var afterFailure = await db.ChannelConnections.AsNoTracking().SingleAsync(c => c.ApiBaseUrl == ChannexStagingClient.StagingBaseUrl);
        Assert.Equal(lastSuccess, afterFailure.LastSuccessfulSyncAt);
        Assert.Equal(ChannexCycleHealth.ApiKeyError, afterFailure.LastError);
        Assert.True(afterFailure.LastSyncAttemptAt > lastSuccess);
        Assert.Equal((LogLevel.Error, "Channex outage: {TenantId}, {Since}, {Reason}"), Assert.Single(logger.Events));

        var hotelPanel = Assert.IsType<ChannexOperationsViewModel>(Assert.IsType<ViewResult>(await Controller(scope.ServiceProvider).Index(default)).Model);
        // Otel paneli kesintiyi sade metinle söyler (401/anahtar talimatı yok); teknik neden platformda kalır (Plan #7).
        Assert.Equal(new ChannexOutage(lastSuccess, IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Owner), hotelPanel.Outage);
        var technical = new ChannexOutage(lastSuccess, ChannexCycleHealth.ApiKeyError);
        await using var platform = provider.CreateAsyncScope();
        var platformController = new PlatformController(platform.ServiceProvider.GetRequiredService<TenantCatalogService>(), null!,
            platform.ServiceProvider.GetRequiredService<ChannexActivationService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var platformList = Assert.IsType<PlatformListViewModel>(Assert.IsType<ViewResult>(await platformController.Index(null, null, null, default)).Model);
        Assert.Equal(technical, Assert.Single(platformList.Rows).ChannexOutage);
        var platformDetail = Assert.IsType<PlatformDetailViewModel>(Assert.IsType<ViewResult>(await platformController.Detail(TenantId, default)).Model);
        Assert.Equal(technical, platformDetail.ChannexOutage);

        remoteStatus = HttpStatusCode.Forbidden;
        // A fresh runtime and logger model a restart. The second notice is still suppressed by the persisted window.
        var restartedLog = new CycleLog();
        await using var restarted = await TenantScopeAsync(provider);
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await ObservedRuntime(restarted.ServiceProvider, restartedLog).RunAsync(default));
        Assert.Empty(restartedLog.Events);
        await db.ChannelSyncIssues.Where(i => i.IssueType == ChannexCycleHealth.OutageIssueType)
            .ExecuteUpdateAsync(update => update.SetProperty(i => i.UpdatedAt, DateTime.UtcNow.AddMinutes(-61)));
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await ObservedRuntime(restarted.ServiceProvider, restartedLog).RunAsync(default));
        Assert.Equal(LogLevel.Error, Assert.Single(restartedLog.Events).Level);

        remoteStatus = HttpStatusCode.OK;
        Assert.Null(await ObservedRuntime(restarted.ServiceProvider, restartedLog).RunAsync(default));
        Assert.Null(await ObservedRuntime(restarted.ServiceProvider, restartedLog).RunAsync(default));
        Assert.Equal((LogLevel.Information, "Channex recovered: {TenantId}"), restartedLog.Events[1]);
        Assert.Equal(2, restartedLog.Events.Count);
        var recovered = await db.ChannelConnections.AsNoTracking().SingleAsync(c => c.Id == afterFailure.Id);
        Assert.True(recovered.LastSuccessfulSyncAt > lastSuccess);
        Assert.Null(recovered.LastError);
        Assert.True((await db.ChannelSyncIssues.AsNoTracking().SingleAsync(i => i.IssueType == ChannexCycleHealth.OutageIssueType)).IsResolved);
        var refreshed = Assert.IsType<PlatformListViewModel>(Assert.IsType<ViewResult>(await platformController.Index(null, null, null, default)).Model);
        Assert.Null(Assert.Single(refreshed.Rows).ChannexOutage);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task CompletedAvailabilityDoesNotHideFailedRatesAndBackoff() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        new R1A06Remote(provider, handler);
        var respond = handler.BeforeResponse!;
        handler.BeforeResponse = (request, ct) => request.RequestUri!.AbsolutePath.EndsWith("/booking_revisions/feed", StringComparison.Ordinal)
            ? Task.FromResult<HttpResponseMessage?>(EmptyHealthFeed()) : respond(request, ct);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var logger = new CycleLog();
        var runtime = ObservedRuntime(scope.ServiceProvider, logger);
        Assert.Null(await runtime.RunAsync(default)); // The first cycle plans and debounces ARI.
        var jobs = await db.ChannelSyncOutbox.Where(j => j.Status == ChannelSyncStatus.Pending).ToListAsync();
        foreach (var job in jobs) job.AvailableAt = DateTime.UtcNow.AddMinutes(-1);
        var connection = await db.ChannelConnections.SingleAsync();
        Assert.Null(connection.LastSuccessfulSyncAt);
        await db.SaveChangesAsync();
        var respondWithFeed = handler.BeforeResponse!;
        handler.BeforeResponse = (request, ct) => request.Method == HttpMethod.Post
            && request.RequestUri!.AbsolutePath.EndsWith("/restrictions", StringComparison.Ordinal)
            ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Forbidden)) : respondWithFeed(request, ct);

        Assert.Equal(ChannexCycleHealth.ApiKeyError, await runtime.RunAsync(default));
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await runtime.RunAsync(default)); // ARI retry is not yet due.
        Assert.Null((await db.ChannelConnections.AsNoTracking().SingleAsync()).LastSuccessfulSyncAt);
        Assert.Contains(await db.ChannelSyncOutbox.AsNoTracking().ToListAsync(), j => j.Operation == ChannelSyncOperation.Availability && j.Status == ChannelSyncStatus.Completed);
        Assert.Single(handler.Requests, r => r.Path == "restrictions");
        Assert.Empty(logger.Events); // First failed cycle is less than thirty minutes old.
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task FailedReadbackStaysUnsuccessfulThroughItsRetryWindow() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        new R1A06Remote(provider, handler);
        var respond = handler.BeforeResponse!;
        var reject = true;
        handler.BeforeResponse = (request, ct) => request.RequestUri!.AbsolutePath.EndsWith("/booking_revisions/feed", StringComparison.Ordinal)
            ? Task.FromResult<HttpResponseMessage?>(EmptyHealthFeed())
            : reject && request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/availability", StringComparison.Ordinal)
                ? Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Forbidden)) : respond(request, ct);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var lastSuccess = await SeedIdleCycleAsync(scope.ServiceProvider);
        await db.ChannexSyncStates.ExecuteUpdateAsync(update => update.SetProperty(s => s.LastReadbackAt, DateTime.UtcNow.AddMinutes(-16)));
        var runtime = ObservedRuntime(scope.ServiceProvider, new CycleLog());
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await runtime.RunAsync(default));
        Assert.NotNull(await runtime.RunAsync(default));
        Assert.Equal(lastSuccess, (await db.ChannelConnections.AsNoTracking().SingleAsync()).LastSuccessfulSyncAt);
        Assert.Single(handler.Requests, r => r.Path.StartsWith("availability?", StringComparison.Ordinal));
        reject = false;
        await db.ChannexSyncStates.ExecuteUpdateAsync(update => update.SetProperty(s => s.LastReadbackAt, DateTime.UtcNow.AddMinutes(-16)));
        db.ChangeTracker.Clear();
        Assert.Null(await runtime.RunAsync(default));
        Assert.True((await db.ChannelConnections.AsNoTracking().SingleAsync()).LastSuccessfulSyncAt > lastSuccess);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task FailedFirstPropertyLookupIsTrackedBeforeAnyBookingOrAriIsProcessed() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.ChannelConnections.ExecuteDeleteAsync();
        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var log = new CycleLog();
        var runtime = ObservedRuntime(scope.ServiceProvider, log);
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await runtime.RunAsync(default));
        Assert.Equal("properties/options", Assert.Single(handler.Requests).Path);
        Assert.Empty(await db.ChannexSyncStates.ToListAsync());
        Assert.Empty(await db.ChannelSyncOutbox.ToListAsync());
        var connection = await db.ChannelConnections.AsNoTracking().Include(c => c.Properties).SingleAsync();
        Assert.False(Assert.Single(connection.Properties).IsActive);
        Assert.Null(connection.LastSuccessfulSyncAt);
        Assert.Equal(ChannexCycleHealth.ApiKeyError, connection.LastError);
        Assert.Empty(log.Events);

        await db.ChannelSyncIssues.ExecuteUpdateAsync(update => update.SetProperty(i => i.CreatedAt, DateTime.UtcNow.AddMinutes(-31)));
        Assert.Equal(ChannexCycleHealth.ApiKeyError, await runtime.RunAsync(default));
        Assert.Equal(LogLevel.Error, Assert.Single(log.Events).Level);
        Assert.NotNull((await scope.ServiceProvider.GetRequiredService<ChannexActivationService>().GetOutagesAsync([TenantId], default)).GetValueOrDefault(TenantId));
    });

    private static async Task<DateTime> SeedIdleCycleAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var connection = await db.ChannelConnections.SingleAsync();
        var now = DateTime.UtcNow;
        var lastSuccess = DateTime.SpecifyKind(now.Date.AddHours(now.Hour - 2), DateTimeKind.Utc);
        connection.LastSuccessfulSyncAt = lastSuccess;
        db.ChannexSyncStates.Add(new ChannexSyncState { ChannelConnectionId = connection.Id,
            LastFullPushAt = now, LastReadbackAt = now, LastReadbackStatus = "full" });
        await db.SaveChangesAsync();
        await db.ChannelSyncOutbox.ExecuteUpdateAsync(update => update.SetProperty(j => j.Status, ChannelSyncStatus.Completed));
        db.ChangeTracker.Clear();
        return lastSuccess;
    }

    private static HttpResponseMessage EmptyHealthFeed() => Ok(new { data = Array.Empty<object>(), meta = new { limit = 100, total = 0 } });

    private static ChannexRuntime ObservedRuntime(IServiceProvider services, CycleLog logger)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var client = services.GetRequiredService<ChannexStagingClient>();
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var sync = new ChannexSyncService(db, client, Options.Create(options));
        var bookings = new ChannexBookingService(db, client, services.GetRequiredService<IDataProtectionProvider>(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), services.GetRequiredService<ITenantContext>()));
        return new ChannexRuntime(db, sync, bookings, client, Guard(services), logger);
    }

    private sealed class CycleLog : ILogger<ChannexRuntime>
    {
        public List<(LogLevel Level, string Template)> Events { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Events.Add((logLevel, ((IReadOnlyList<KeyValuePair<string, object?>>)state!)[^1].Value!.ToString()!));
    }
}
