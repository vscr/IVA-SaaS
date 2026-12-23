using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A15PropertyChangeProtectFailureRollsBackSettingsAndActivationTogether() => WithPostgresAsync(async (provider, handler, protection) =>
    {
        await SeedAsync(provider);
        const string replacementProperty = "55555555-5555-4555-8555-555555555555";
        string beforeCredential, beforeJobs;
        await using (var before = await TenantScopeAsync(provider))
        {
            var db = before.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            beforeCredential = (await db.TenantIntegrationCredentials.AsNoTracking().SingleAsync()).ProtectedPayload;
            beforeJobs = JsonSerializer.Serialize(await db.ChannelSyncOutbox.AsNoTracking().OrderBy(j => j.Id).ToListAsync());
        }

        protection.FailProtect = true;
        try
        {
            await using var changing = await TenantScopeAsync(provider);
            var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false, replacementProperty));
            Assert.NotNull(saved.Error);
            Assert.Null(saved.Message);
        }
        finally { protection.FailProtect = false; }

        await using var fresh = await TenantScopeAsync(provider);
        var currentDb = fresh.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await currentDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
        var options = fresh.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        Assert.Equal((StagingKey, PropertyId), (options.ApiKey, options.PropertyId));
        Assert.True(tenant.ChannexWebhookEnabled);
        Assert.Equal((OldWebhookId, PropertyId), (tenant.ChannexWebhookExternalId, tenant.ChannexWebhookPropertyId));
        Assert.Equal(beforeCredential, (await currentDb.TenantIntegrationCredentials.AsNoTracking().SingleAsync()).ProtectedPayload);
        Assert.Equal(beforeJobs, JsonSerializer.Serialize(await currentDb.ChannelSyncOutbox.AsNoTracking().OrderBy(j => j.Id).ToListAsync()));
        await Guard(fresh.ServiceProvider).EnsureActiveAsync(options, default);
        Assert.Empty(handler.Requests);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A15RefreshReadbackFailureKeepsNewConnectionClosedAndRetryReusesWebhook() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        const string replacementProperty = "55555555-5555-4555-8555-555555555555";
        var webhookReads = 0;
        handler.BeforeResponse = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/properties/options", StringComparison.Ordinal))
                return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                    { data = new[] { new { id = replacementProperty, attributes = new { title = "New Hotel", currency = "TRY" } } } })) });
            if (request.Method == HttpMethod.Get && path.EndsWith("/webhooks", StringComparison.Ordinal)
                && ++webhookReads == 2)
                return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.BadRequest)
                    { Content = new StringContent("{\"errors\":{\"title\":\"synthetic readback failure\"}}") });
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        await using (var connecting = await TenantScopeAsync(provider))
        {
            var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false, replacementProperty));
            Assert.NotNull(saved.Error);
        }

        await using (var closed = await TenantScopeAsync(provider))
        {
            var db = closed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var options = closed.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
            Assert.Equal(("replacement-key", replacementProperty), (options.ApiKey, options.PropertyId));
            Assert.False((await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled);
            var calls = handler.Requests.Count;
            await Assert.ThrowsAsync<ChannexStagingException>(() => R1Runtime(closed.ServiceProvider, handler).RunAsync(default));
            Assert.Equal(calls, handler.Requests.Count);
        }

        await using (var holder = await TenantScopeAsync(provider))
        {
            await using var gate = new ChannexDatabaseLock(holder.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await gate.AcquireAsync(default);
            await using var blocked = await TenantScopeAsync(provider);
            var calls = handler.Requests.Count;
            await Assert.ThrowsAsync<ChannexStagingException>(() => blocked.ServiceProvider
                .GetRequiredService<ChannexActivationService>().RefreshAsync(TenantId));
            Assert.Equal(calls, handler.Requests.Count);
        }
        await using (var stillClosed = await TenantScopeAsync(provider))
            Assert.False((await stillClosed.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled);

        await using (var retry = await TenantScopeAsync(provider))
        {
            var state = await retry.ServiceProvider.GetRequiredService<ChannexActivationService>().RefreshAsync(TenantId);
            Assert.Equal(ChannexActivationState.Active, state.State);
        }
        Assert.Equal(1, handler.Requests.Count(r => r.Path == "webhooks")); // POST create only once
        await using var final = await TenantScopeAsync(provider);
        var finalOptions = final.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var tenant = await final.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
        Assert.True(tenant.ChannexWebhookEnabled);
        Assert.Equal(replacementProperty, tenant.ChannexWebhookPropertyId);
        await Guard(final.ServiceProvider).EnsureActiveAsync(finalOptions, default);
    });

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("inactive")]
    [InlineData("module")]
    public Task R1A02PrimedModuleStateCannotBypassFreshRuntimeGuard(string mutation) => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using var stale = await TenantScopeAsync(provider);
        var services = stale.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var trackedTenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var modules = new ModuleService(new SiteSettingService(db));
        Assert.True(await modules.IsEnabledAsync(ModuleKeys.ChannelChannex));
        var primedModuleStates = await modules.GetModuleStatesAsync();
        Assert.True(primedModuleStates[ModuleKeys.ChannelChannex]);
        var runtime = R1Runtime(services, handler);

        await using (var platform = provider.CreateAsyncScope())
        {
            var platformDb = platform.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var current = await platformDb.Tenants.SingleAsync(t => t.Id == TenantId);
            if (mutation == "inactive") current.IsActive = false;
            else current.AllowedModulesJson = "[]";
            await platformDb.SaveChangesAsync();
        }
        Assert.True(trackedTenant.IsActive); // the runtime scope still holds its old tracked tenant
        Assert.Contains(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(trackedTenant.AllowedModulesJson));
        Assert.True(primedModuleStates[ModuleKeys.ChannelChannex]);
        Assert.True((await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled);
        var before = await R1BusinessSnapshotAsync(provider);
        await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RunAsync(default));
        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            runtime.ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default));
        Assert.Empty(handler.Requests);
        Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
    });

    private static readonly string[] R1Mutations =
        ["disabled", "inactive", "module", "environment", "property", "key", "secret", "timezone", "horizon", "ciphertext"];

    [Theory]
    [InlineData("disabled")]
    [InlineData("inactive")]
    [InlineData("module")]
    [InlineData("environment")]
    [InlineData("property")]
    [InlineData("key")]
    [InlineData("secret")]
    [InlineData("timezone")]
    [InlineData("horizon")]
    [InlineData("ciphertext")]
    public async Task R1GuardReadsCommittedStateInsteadOfTrackedSnapshot(string mutation)
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using var staleScope = await TenantScopeAsync(provider);
        var services = staleScope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var tracked = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        var trackedCredential = await db.TenantIntegrationCredentials.SingleAsync();
        var oldCiphertext = trackedCredential.ProtectedPayload;
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var guard = Guard(services);
        await guard.EnsureActiveAsync(options, default);

        await R1MutateAsync(provider, mutation);
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => guard.EnsureActiveAsync(options, default));
        Assert.True(tracked.IsActive);
        Assert.True(tracked.ChannexWebhookEnabled);
        Assert.Contains(ModuleKeys.ChannelChannex, tracked.AllowedModulesJson);
        Assert.Equal(oldCiphertext, trackedCredential.ProtectedPayload);
        Assert.DoesNotContain(StagingKey, error.Message);
        Assert.DoesNotContain(new string('s', 40), error.Message);
        Assert.Empty(handler.Requests);
    }

    // Actual PostgreSQL runtime and controller entry points; the scope/options/EF tracking are captured
    // before a separate committed update. No timing sleep or real Channex request is used.
    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1StaleRuntimeAndManualEntriesRejectBeforeHttpOrBusinessWrites() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        foreach (var mutation in R1Mutations)
        {
            await R1RestoreAsync(provider);
            await using var stale = await TenantScopeAsync(provider);
            var db = stale.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Tenants.SingleAsync(t => t.Id == TenantId);
            await db.TenantIntegrationCredentials.SingleAsync();
            var controller = Controller(stale.ServiceProvider);
            var runtime = R1Runtime(stale.ServiceProvider, handler);
            await R1MutateAsync(provider, mutation);
            var before = await R1BusinessSnapshotAsync(provider);

            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RunAsync(default));
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default));
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.DoctorReportAsync(default));
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RecoverAsync(DateTimeOffset.UtcNow.AddHours(-1), default));
            foreach (var action in new Func<Task>[] {
                async () => { await controller.Run(default); }, async () => { await controller.Doctor(default); },
                async () => { await controller.Recover(DateTimeOffset.UtcNow.AddHours(-1), default); },
                async () => { await controller.ContentSync(default); }, async () => { await controller.QueueFull(default); },
                async () => { await controller.Retry(1, default); }, async () => { await controller.InitializeRoomTypes(default); },
                async () => { await controller.RepairRoomType(1, default); },
                async () => { await controller.BindPendingRoomType(1, null, null, default); } })
            {
                controller.TempData.Clear();
                await action();
                Assert.NotNull(controller.TempData["ChannexError"]);
                Assert.Null(controller.TempData["ChannexMessage"]);
            }
            controller.TempData.Clear();
            var roomPage = Assert.IsType<Microsoft.AspNetCore.Mvc.ViewResult>(await controller.RoomTypes(default));
            var roomModel = Assert.IsType<Web.Models.ChannexRoomTypesViewModel>(roomPage.Model);
            Assert.Single(roomModel.Types);
            Assert.Contains("Uzak oda tipi durumu doğrulanamadı", roomModel.Error);
            Assert.Empty(handler.Requests);
            Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        }
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1CorruptSavedCredentialsCannotUseValidTenantFallbackAtRuntime() => WithPostgresAsync(
        async (provider, handler, _) =>
        {
            await SeedAsync(provider);
            await R1MutateAsync(provider, "ciphertext");
            await using var scope = await TenantScopeAsync(provider);
            var services = scope.ServiceProvider;
            var store = services.GetRequiredService<TenantIntegrationStore>();
            Assert.Throws<IntegrationCredentialException>(() => store.Read<ChannexOptions>("Channex"));
            var options = store.ResolveChannexOptions(
                services.GetRequiredService<IConfiguration>(),
                services.GetRequiredService<Core.Interfaces.ITenantContext>());
            Assert.Empty(options.ApiKey);
            Assert.Empty(options.PropertyId);
            var db = services.GetRequiredService<ApplicationDbContext>();
            var client = services.GetRequiredService<ChannexStagingClient>();
            var sync = new ChannexSyncService(db, client, Microsoft.Extensions.Options.Options.Create(options));
            var runtime = new ChannexRuntime(db, sync, null!, client, Guard(services));
            var before = await R1BusinessSnapshotAsync(provider);

            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RunAsync(default));
            Assert.Empty(handler.Requests);
            Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        }, withTenantFallback: true);

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task R1ConnectDisablesNewScopeWhileRefreshIsPausedAndReactivatesOnSuccess(bool changeProperty) => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        var targetProperty = changeProperty ? "55555555-5555-4555-8555-555555555555" : PropertyId;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.BeforeResponse = async (request, ct) =>
        {
            if (changeProperty && request.RequestUri!.AbsolutePath.EndsWith("/properties/options", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    { data = new[] { new { id = targetProperty, attributes = new { title = "Hotel", currency = "TRY" } } } }))
                };
            if (request.RequestUri!.AbsolutePath.EndsWith("/webhooks", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
            return null;
        };
        await using var connecting = await TenantScopeAsync(provider);
        var connect = provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false, targetProperty));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using var fresh = await TenantScopeAsync(provider);
            var db = fresh.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId);
            Assert.False(tenant.ChannexWebhookEnabled);
            Assert.Equal(OldWebhookId, tenant.ChannexWebhookExternalId);
            Assert.All(await db.ChannelSyncOutbox.ToListAsync(), j => Assert.Equal(Core.Enums.ChannelSyncStatus.Pending, j.Status));
            var options = fresh.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
            Assert.Equal("replacement-key", options.ApiKey);
            Assert.Equal(targetProperty, options.PropertyId);
            await Assert.ThrowsAsync<ChannexStagingException>(() => Guard(fresh.ServiceProvider).EnsureActiveAsync(options, default));
            var calls = handler.Requests.Count;
            // Refresh holds the lock: Run must refuse rather than starting with its newly saved credentials.
            await Assert.ThrowsAsync<ChannexStagingException>(() => R1Runtime(fresh.ServiceProvider, handler).RunAsync(default));
            Assert.Equal(calls, handler.Requests.Count);
        }
        finally { release.TrySetResult(); await connect; }
        Assert.Null((await connect).Error);
        await using var verified = await TenantScopeAsync(provider);
        var current = verified.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        await Guard(verified.ServiceProvider).EnsureActiveAsync(current, default);
        Assert.Equal(targetProperty, (await verified.ServiceProvider.GetRequiredService<ApplicationDbContext>()
            .Tenants.AsNoTracking().SingleAsync(t => t.Id == TenantId)).ChannexWebhookPropertyId);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1SameEnvironmentSettingsRollbackAndRefreshFailureStayConsistent() => WithPostgresAsync(async (provider, handler, protection) =>
    {
        await SeedAsync(provider);
        await using (var holder = await TenantScopeAsync(provider))
        {
            await using var gate = new ChannexDatabaseLock(holder.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await gate.AcquireAsync(default);
            await using var blocked = await TenantScopeAsync(provider);
            var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false));
            Assert.NotNull(saved.Error);
            Assert.Null(saved.Message);
            await Assert.ThrowsAsync<ChannexStagingException>(() =>
                blocked.ServiceProvider.GetRequiredService<ChannexActivationService>()
                    .RefreshAsync(TenantId, default));
            Assert.Empty(handler.Requests);
        }
        await AssertUnchangedAsync(provider);
        protection.FailProtect = true;
        await using (var failed = await TenantScopeAsync(provider))
        {
            var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false));
            Assert.NotNull(saved.Error);
        }
        protection.FailProtect = false;
        await AssertUnchangedAsync(provider);
        Assert.Empty(handler.Requests);

        handler.BeforeResponse = (_, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.BadRequest)
            { Content = new StringContent("{\"errors\":{\"title\":\"test rejection\"}}") });
        await using (var failedRefresh = await TenantScopeAsync(provider))
            await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false));
        await using var fresh = await TenantScopeAsync(provider);
        var db = fresh.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.False((await db.Tenants.SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled);
        var options = fresh.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        Assert.Equal("replacement-key", options.ApiKey);
        var calls = handler.Requests.Count;
        await Assert.ThrowsAsync<ChannexStagingException>(() => R1Runtime(fresh.ServiceProvider, handler).RunAsync(default));
        Assert.Equal(calls, handler.Requests.Count);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1BusyRuntimeCallsReleaseConnectionsAndRecoverHasSingleLockOwner() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using (var holder = await TenantScopeAsync(provider))
        {
            await using var gate = new ChannexDatabaseLock(holder.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await gate.AcquireAsync(default);
            await using var blocked = await TenantScopeAsync(provider);
            var runtime = R1Runtime(blocked.ServiceProvider, handler);
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RunAsync(default));
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.DoctorReportAsync(default));
            await Assert.ThrowsAsync<ChannexStagingException>(() => runtime.RecoverAsync(DateTimeOffset.UtcNow.AddHours(-1), default));
            var roomPage = Assert.IsType<Microsoft.AspNetCore.Mvc.ViewResult>(
                await Controller(blocked.ServiceProvider).RoomTypes(default));
            var roomModel = Assert.IsType<Web.Models.ChannexRoomTypesViewModel>(roomPage.Model);
            Assert.Single(roomModel.Types);
            // A held lock is not a mapping problem (Prova Channex test, 03.11.2026): no error box, busy notice instead.
            Assert.Null(roomModel.Error);
            Assert.True(roomModel.RemoteCheckBusy); Assert.False(roomModel.RemoteChecked);
            Assert.False(roomModel.Types[0].RemoteStatusKnown);
            Assert.Equal(System.Data.ConnectionState.Closed, blocked.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetDbConnection().State);
            Assert.Empty(handler.Requests);
        }
        var checkedLock = false;
        handler.BeforeResponse = async (request, ct) =>
        {
            await using var competing = await TenantScopeAsync(provider);
            await using var gate = new ChannexDatabaseLock(competing.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await Assert.ThrowsAsync<ChannexStagingException>(() => gate.AcquireAsync(ct));
            checkedLock = true;
            var body = request.RequestUri!.AbsolutePath.EndsWith("/properties/options", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(new { data = new[] { new { id = PropertyId,
                    attributes = new { title = "Hotel", currency = "TRY" } } } })
                : "{\"data\":[],\"meta\":{\"total\":0,\"limit\":100}}";
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(body) };
        };
        await using var active = await TenantScopeAsync(provider);
        var controller = Controller(active.ServiceProvider);
        await controller.Recover(DateTimeOffset.UtcNow.AddHours(-1), default);
        Assert.Null(controller.TempData["ChannexError"]);
        Assert.NotNull(controller.TempData["ChannexMessage"]);
        Assert.True(checkedLock);
        var requestCount = handler.Requests.Count;
        var healthyPage = Assert.IsType<Microsoft.AspNetCore.Mvc.ViewResult>(await controller.RoomTypes(default));
        var healthyModel = Assert.IsType<Web.Models.ChannexRoomTypesViewModel>(healthyPage.Model);
        Assert.Null(healthyModel.Error);
        Assert.True(healthyModel.RemoteChecked); Assert.False(healthyModel.RemoteCheckBusy);
        Assert.True(Assert.Single(healthyModel.Types).RemoteStatusKnown);
        Assert.True(handler.Requests.Count > requestCount);
        var observer = new R1LockObservingGuard(Guard(active.ServiceProvider), async ct => {
            await using var competing = await TenantScopeAsync(provider);
            await using var competingGate = new ChannexDatabaseLock(competing.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await Assert.ThrowsAsync<ChannexStagingException>(() => competingGate.AcquireAsync(ct));
        });
        // Verify the guard call itself, not a later HTTP call: all three runtime entry points must
        // hold the lock before invoking the real guard. Stop deliberately after validation so this
        // ordering test cannot pass by accidentally exercising a later side effect instead.
        var checkedRuntime = R1Runtime(active.ServiceProvider, handler, new R1StopAfterGuard(observer));
        var before = await R1BusinessSnapshotAsync(provider);
        var httpCount = handler.Requests.Count;
        await Assert.ThrowsAsync<R1ValidatedSentinel>(() => checkedRuntime.RunAsync(default));
        await Assert.ThrowsAsync<R1ValidatedSentinel>(() => checkedRuntime.DoctorReportAsync(default));
        await Assert.ThrowsAsync<R1ValidatedSentinel>(() => checkedRuntime.RecoverAsync(DateTimeOffset.UtcNow.AddHours(-1), default));
        Assert.Equal(3, observer.Calls);
        Assert.Equal(httpCount, handler.Requests.Count);
        Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        await using var finalScope = await TenantScopeAsync(provider);
        await using var finalGate = new ChannexDatabaseLock(finalScope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        await finalGate.AcquireAsync(default);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1ActiveWebhookReceivesPersistsAndAcknowledgesUnderTheGuardedLock() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using var active = await TenantScopeAsync(provider);
        var services = active.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.Members.Add(new Core.Entities.ChannelRoomTypeMember {
            Room = new Core.Entities.Room { RoomCode = "101", Name = "Room 101", Capacity = 2, BasePrice = 1000 }, IsActive = true });
        await db.SaveChangesAsync();
        const string revisionId = "77777777-7777-4777-8777-777777777777";
        const string bookingId = "88888888-8888-4888-8888-888888888888";
        var acked = false;
        handler.BeforeResponse = (request, _) =>
        {
            object body;
            if (request.RequestUri!.AbsolutePath.EndsWith("/ack", StringComparison.Ordinal))
            {
                acked = true; body = new { data = new { } };
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/feed", StringComparison.Ordinal))
                body = new { data = acked ? Array.Empty<object>() : new object[] { new { id = revisionId, attributes = new {
                    booking_id = bookingId, property_id = PropertyId, status = "new", currency = "TRY", ota_name = "Booking.com",
                    ota_reservation_code = "R1A-BOOKING", arrival_date = "2030-01-01", departure_date = "2030-01-03", amount = "2000.00",
                    customer = new { name = "Synthetic", surname = "Guest" },
                    rooms = new[] { new { room_type_id = type.ExternalRoomTypeId, rate_plan_id = type.ExternalRatePlanId,
                        checkin_date = "2030-01-01", checkout_date = "2030-01-03", amount = "2000.00", occupancy = new { adults = 2 } } }
                } } }, meta = new { total = acked ? 0 : 1, limit = 100 } };
            else throw new InvalidOperationException("Unexpected R1A request.");
            return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
        };
        var client = services.GetRequiredService<ChannexStagingClient>();
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var sync = new ChannexSyncService(db, client, Microsoft.Extensions.Options.Options.Create(options));
        var bookings = new ChannexBookingService(db, client, services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
            new Infrastructure.Services.Tenancy.TenantMemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                services.GetRequiredService<Core.Interfaces.ITenantContext>()));
        var observed = new R1LockObservingGuard(Guard(services), async ct => {
            await using var other = await TenantScopeAsync(provider);
            await using var gate = new ChannexDatabaseLock(other.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await Assert.ThrowsAsync<ChannexStagingException>(() => gate.AcquireAsync(ct));
        });
        var runtime = new ChannexRuntime(db, sync, bookings, client, observed);
        await runtime.ReceiveBookingWebhookAsync(_ => Task.FromResult(true), default);
        Assert.Equal(1, observed.Calls);
        Assert.True(acked);
        var revision = await db.ChannelBookingRevisions.SingleAsync();
        Assert.NotNull(revision.ProcessedAt);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.False(revision.RequiresReview);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.Empty(await db.ChannelSyncIssues.ToListAsync());
        Assert.NotNull((await db.ChannexSyncStates.SingleAsync()).LastFeedPollAt);
        Assert.All(handler.Requests, r => Assert.Equal(("staging.channex.io", StagingKey), (r.Host, r.Key)));
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1TenantBWorksWhileTenantAIsLockedAndDisabled() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        const string propertyB = "66666666-6666-4666-8666-666666666666";
        await using (var platform = provider.CreateAsyncScope())
        {
            var db = platform.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Tenants.Add(new Core.Entities.Tenant { Id = tenantB, Slug = "hotel-b", Name = "Hotel B", IsActive = true,
                AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex }),
                ChannexWebhookEnabled = true, ChannexWebhookPropertyId = propertyB });
            await db.SaveChangesAsync();
        }
        await using var activeB = await TenantScopeAsync(provider, tenantB);
        var bServices = activeB.ServiceProvider;
        await bServices.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
            { ApiKey = "tenant-b-key", PropertyId = propertyB, WebhookSecret = new string('b', 40) });
        var bDb = bServices.GetRequiredService<ApplicationDbContext>();
        bDb.ChannelConnections.Add(new Core.Entities.ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
            ApiBaseUrl = ChannexStagingClient.StagingBaseUrl, DisplayName = "B",
            Properties = [new Core.Entities.ChannelPropertyMapping { ExternalPropertyId = propertyB, PropertyName = "B" }] });
        await bDb.SaveChangesAsync();
        await using var holder = await TenantScopeAsync(provider);
        var aDb = holder.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var gate = new ChannexDatabaseLock(aDb);
        await gate.AcquireAsync(default);
        (await aDb.Tenants.SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled = false;
        await aDb.SaveChangesAsync();
        handler.BeforeResponse = (request, _) => {
            Assert.Contains("booking_revisions?", request.RequestUri!.PathAndQuery);
            return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[],\"meta\":{\"total\":0,\"limit\":100}}") });
        };
        await R1Runtime(bServices, handler).RecoverAsync(DateTimeOffset.UtcNow.AddHours(-1), default);
        var call = Assert.Single(handler.Requests);
        Assert.Equal("tenant-b-key", call.Key);
        Assert.True((await bDb.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantB)).ChannexWebhookEnabled);
    });

    private sealed class R1LockObservingGuard(IChannexRuntimeGuard inner, Func<CancellationToken, Task> assertHeld) : IChannexRuntimeGuard
    {
        public int Calls { get; private set; }
        public async Task EnsureActiveAsync(ChannexOptions options, CancellationToken ct)
        {
            await assertHeld(ct); // Moving the runtime's guard ahead of its lock makes this assertion fail.
            Calls++;
            await inner.EnsureActiveAsync(options, ct);
        }
    }

    private sealed class R1ValidatedSentinel : Exception;
    private sealed class R1StopAfterGuard(IChannexRuntimeGuard inner) : IChannexRuntimeGuard
    {
        public async Task EnsureActiveAsync(ChannexOptions options, CancellationToken ct)
        {
            await inner.EnsureActiveAsync(options, ct);
            throw new R1ValidatedSentinel();
        }
    }

    private static ChannexRuntimeGuard Guard(IServiceProvider services) => new(
        services.GetRequiredService<ApplicationDbContext>(), services.GetRequiredService<TenantIntegrationStore>(),
        services.GetRequiredService<IConfiguration>(), services.GetRequiredService<Core.Interfaces.ITenantContext>());

    private static ChannexRuntime R1Runtime(IServiceProvider services, Recorder handler, IChannexRuntimeGuard? guard = null)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var client = services.GetRequiredService<ChannexStagingClient>();
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        var sync = new ChannexSyncService(db, client, Microsoft.Extensions.Options.Options.Create(options));
        // Guard rejection / empty recovery paths must not reach booking processing.
        return new ChannexRuntime(db, sync, null!, client, guard ?? Guard(services));
    }

    private static async Task R1MutateAsync(ServiceProvider provider, string mutation)
    {
        await using var change = await TenantScopeAsync(provider);
        var db = change.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        var store = change.ServiceProvider.GetRequiredService<TenantIntegrationStore>();
        var options = store.Read<ChannexOptions>("Channex")!;
        switch (mutation)
        {
            case "disabled": tenant.ChannexWebhookEnabled = false; break;
            case "inactive": tenant.IsActive = false; break;
            case "module": tenant.AllowedModulesJson = "[]"; break;
            case "environment": options.Environment = ChannexEnvironment.Production; break;
            case "property": options.PropertyId = tenant.ChannexWebhookPropertyId = "55555555-5555-4555-8555-555555555555"; break;
            case "key": options.ApiKey = "replacement-key"; break;
            case "secret": options.WebhookSecret = new string('n', 40); break;
            case "timezone": options.TimeZoneId = "UTC"; break;
            case "horizon": options.HorizonDays = 60; break;
            case "ciphertext": (await db.TenantIntegrationCredentials.SingleAsync()).ProtectedPayload = "corrupt"; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        if (mutation != "ciphertext") await store.SaveChannexPlatformSettingsAsync(options);
        else await db.SaveChangesAsync();
    }

    private static async Task R1RestoreAsync(ServiceProvider provider)
    {
        await using var platform = provider.CreateAsyncScope();
        var db = platform.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        tenant.IsActive = true; tenant.AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex });
        tenant.ChannexWebhookEnabled = true; tenant.ChannexWebhookPropertyId = PropertyId;
        await db.SaveChangesAsync();
        await using var scope = await TenantScopeAsync(provider);
        await scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
        { ApiKey = StagingKey, PropertyId = PropertyId, WebhookSecret = new string('s', 40), HorizonDays = 90, TimeZoneId = "Europe/Istanbul" });
    }

    private static async Task<string> R1BusinessSnapshotAsync(ServiceProvider provider)
    {
        // Platform context remains available even when a test has deactivated the tenant.
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return JsonSerializer.Serialize(new {
            Jobs = await db.ChannelSyncOutbox.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            States = await db.ChannexSyncStates.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            Revisions = await db.ChannelBookingRevisions.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            Issues = await db.ChannelSyncIssues.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            Reservations = await db.Reservations.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync()
        });
    }
}
