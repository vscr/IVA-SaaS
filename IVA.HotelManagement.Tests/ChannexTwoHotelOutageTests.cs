extern alias WebHost;

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using TenantIntegrationStore = WebHost::IVA.HotelManagement.Web.Services.TenantIntegrationStore;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexTwoHotelOutageTests
{
    private const string OldKey = "synthetic-a-before-rotation";
    private const string NewKey = "synthetic-a-after-rotation";
    private const string HealthyKey = "synthetic-b";
    private const string PropertyA = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
    private const string PropertyB = "bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb";
    private const string Outage = "itibarıyla çalışmıyor";
    private const string Badge = "Channex kesintisi";

    private const string HotelPanel = "/admin/ChannelManager";
    private const string LegacyHotelPanel = "/Admin/Channex";
    private const string Feed = "booking_revisions/feed";
    private const string KeyInstruction = "Platformdan yeni anahtar girin.";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task WorkerThrottlesOutageErrorsAndKeepsHotelViewsIsolatedUntilRecovery()
    {
        await using var hotels = await StartAsync();

        var recent = await SetSuccessAgeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(29));
        Assert.Contains((OldKey, Feed), await hotels.RunCycleAsync());
        Assert.Empty(hotels.Logs.Errors);
        await AssertFailedCycleAsync(hotels, recent);
        Assert.DoesNotContain(Outage, Decode(await IsolatedSaasHost.PageAsync(hotels.HotelA, HotelPanel)));

        var old = await SetSuccessAgeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(31), ageFeed: true);
        var bBefore = await SuccessAsync(hotels.Host, hotels.B);
        var calls = await hotels.RunCycleAsync();
        Assert.Contains((OldKey, Feed), calls);
        Assert.Contains((HealthyKey, Feed), calls);
        await AssertFailedCycleAsync(hotels, old);
        Assert.True(await SuccessAsync(hotels.Host, hotels.B) > bBefore);
        AssertOutageError(Assert.Single(hotels.Logs.Errors), hotels.A, old);
        await hotels.AssertOutageViewsAsync(expected: true);
        Assert.Contains("Kesinti var", Decode(await IsolatedSaasHost.PageAsync(hotels.HotelA, HotelPanel)));

        hotels.Remote.AStatus = HttpStatusCode.Forbidden;
        await AgeNoticeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(59));
        Assert.Contains((OldKey, Feed), await hotels.RunCycleAsync());
        await AssertFailedCycleAsync(hotels, old);
        Assert.Single(hotels.Logs.Errors);

        await AgeNoticeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(61));
        Assert.Contains((OldKey, Feed), await hotels.RunCycleAsync());
        await AssertFailedCycleAsync(hotels, old);
        Assert.Collection(hotels.Logs.Errors,
            entry => AssertOutageError(entry, hotels.A, old),
            entry => AssertOutageError(entry, hotels.A, old));

        hotels.Remote.AStatus = HttpStatusCode.OK;
        Assert.Contains((OldKey, Feed), await hotels.RunCycleAsync());
        Assert.True(await SuccessAsync(hotels.Host, hotels.A) > old);
        var recovered = Assert.Single(hotels.Logs.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Equal("Channex recovered: {TenantId}", recovered.Fields["{OriginalFormat}"]);
        Assert.Equal(hotels.A.Id, recovered.Fields["TenantId"]);
        await hotels.AssertOutageViewsAsync(expected: false);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformKeyRotationRecoversHotelAndDisablingStopsOnlyThatHotel()
    {
        await using var hotels = await StartAsync();

        var old = await SetSuccessAgeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(31));
        Assert.Contains((OldKey, Feed), await hotels.RunCycleAsync());
        await hotels.AssertOutageViewsAsync(expected: true);

        using (var save = await IsolatedSaasHost.PostAsync(hotels.Platform, hotels.ADetail + "/Channex",
            hotels.ADetail + "/Channex/Connection", new()
            {
                ["ApiKey"] = NewKey,
                ["PropertyId"] = PropertyA,
                ["Environment"] = "Staging",
                ["HorizonDays"] = "3"
            }))
        {
            Assert.Equal(HttpStatusCode.Redirect, save.StatusCode);
        }
        await hotels.AssertOutageViewsAsync(expected: true);

        var rotationCalls = await hotels.RunCycleAsync();
        Assert.Contains((NewKey, Feed), rotationCalls);
        Assert.DoesNotContain(rotationCalls, call => call.Key == OldKey);
        Assert.True(await SuccessAsync(hotels.Host, hotels.A) > old);
        await hotels.AssertOutageViewsAsync(expected: false);

        hotels.Remote.RejectNewKeyFeed = true;
        await SetSuccessAgeAsync(hotels.Host, hotels.A, TimeSpan.FromMinutes(31));
        Assert.Contains((NewKey, Feed), await hotels.RunCycleAsync());
        await hotels.AssertOutageViewsAsync(expected: true);

        using (var disable = await IsolatedSaasHost.PostAsync(hotels.Platform, hotels.ADetail,
            hotels.ADetail + "/Channex/Disable", new()))
        {
            Assert.Equal(HttpStatusCode.Redirect, disable.StatusCode);
        }
        var errorsBefore = hotels.Logs.Errors.Count();
        var bBefore = await SuccessAsync(hotels.Host, hotels.B);
        var disabledCalls = await hotels.RunCycleAsync();
        Assert.Single(disabledCalls, call => call == (HealthyKey, Feed));
        Assert.All(disabledCalls, call => Assert.Equal(HealthyKey, call.Key));
        Assert.Equal(errorsBefore, hotels.Logs.Errors.Count());
        Assert.True(await SuccessAsync(hotels.Host, hotels.B) > bBefore);

        using var disabled = await hotels.HotelA.GetAsync(HotelPanel);
        Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
        using var disabledLegacy = await hotels.HotelA.GetAsync(LegacyHotelPanel);
        Assert.Equal(HttpStatusCode.NotFound, disabledLegacy.StatusCode);
        Assert.DoesNotContain(Badge, Decode(await IsolatedSaasHost.PageAsync(hotels.Platform, "/Platform")));
        var detail = Decode(await IsolatedSaasHost.PageAsync(hotels.Platform, hotels.ADetail));
        Assert.DoesNotContain(Outage, detail);
        Assert.Contains("Kapalı", detail);
        Assert.DoesNotContain(Outage, Decode(await IsolatedSaasHost.PageAsync(hotels.HotelB, HotelPanel)));
    }

    private static async Task AssertFailedCycleAsync(TwoHotels hotels, DateTime expectedSuccess)
    {
        await using var scope = await ScopedAsync(hotels.Host, hotels.A.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var connection = await db.ChannelConnections.AsNoTracking().SingleAsync();
        Assert.Equal(expectedSuccess, connection.LastSuccessfulSyncAt);
        Assert.Contains(KeyInstruction, connection.LastError);
        Assert.False(await db.ChannelSyncOutbox.AnyAsync(job => job.Status != ChannelSyncStatus.Completed));
    }

    private static void AssertOutageError(CycleLog entry, Hotel hotel, DateTime since)
    {
        Assert.Equal("Channex outage: {TenantId}, {Since}, {Reason}", entry.Fields["{OriginalFormat}"]);
        Assert.Equal(hotel.Id, entry.Fields["TenantId"]);
        Assert.Equal(since, entry.Fields["Since"]);
        Assert.Equal(ChannexCycleHealth.ApiKeyError, entry.Fields["Reason"]);
    }

    private static string Decode(string html) => WebUtility.HtmlDecode(html);

    private sealed class TwoHotels(IsolatedSaasHost host, Hotel a, Hotel b, Stub remote, CycleLogs logs,
        HttpClient platform, HttpClient hotelA, HttpClient hotelB) : IAsyncDisposable
    {
        public Hotel A { get; } = a;
        public Hotel B { get; } = b;
        public Stub Remote { get; } = remote;
        public CycleLogs Logs { get; } = logs;
        public IsolatedSaasHost Host { get; } = host;
        public HttpClient Platform { get; } = platform;
        public HttpClient HotelA { get; } = hotelA;
        public HttpClient HotelB { get; } = hotelB;
        public string ADetail => $"/Platform/{A.Id}";

        public async Task<(string Key, string Path)[]> RunCycleAsync()
        {
            var callsBefore = Remote.Calls.Count;
            await TickAsync(Host);
            return Remote.Calls.Skip(callsBefore).ToArray();
        }

        public async Task AssertOutageViewsAsync(bool expected)
        {
            var panelA = Decode(await IsolatedSaasHost.PageAsync(HotelA, HotelPanel));
            var detailA = Decode(await IsolatedSaasHost.PageAsync(Platform, ADetail));
            var list = Decode(await IsolatedSaasHost.PageAsync(Platform, "/Platform"));
            if (expected)
            {
                Assert.Contains(Outage, panelA);
                Assert.Contains(Outage, detailA);
                // Teknik neden (anahtar talimatı) yalnız platformda; otel sahibi sade metni görür (Plan #7).
                Assert.DoesNotContain(KeyInstruction, panelA);
                Assert.Contains(WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Owner, panelA);
                Assert.Contains(KeyInstruction, detailA);
                Assert.Contains($"{ADetail}#channex-title", list);
                Assert.Contains(Badge, list);
            }
            else
            {
                Assert.DoesNotContain(Outage, panelA);
                Assert.DoesNotContain(Outage, detailA);
                Assert.DoesNotContain(Badge, detailA);
                Assert.DoesNotContain($"{ADetail}#channex-title", list);
            }

            Assert.DoesNotContain(Outage, Decode(await IsolatedSaasHost.PageAsync(HotelB, HotelPanel)));
            var detailB = $"/Platform/{B.Id}";
            Assert.DoesNotContain(Outage, Decode(await IsolatedSaasHost.PageAsync(Platform, detailB)));
            Assert.DoesNotContain($"{detailB}#channex-title", list);
        }

        public async ValueTask DisposeAsync()
        {
            Platform.Dispose();
            HotelA.Dispose();
            HotelB.Dispose();
            await Host.DisposeAsync();
        }
    }

    private static async Task<TwoHotels> StartAsync()
    {
        var remote = new Stub();
        var logs = new CycleLogs();
        var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
        {
            services.RemoveAll<ChannexStagingClient>();
            services.AddScoped(_ => new ChannexStagingClient(new HttpClient(remote, disposeHandler: false)));
            services.AddSingleton<ILogger<ChannexRuntime>>(logs);
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService, NoOpEmail>();
        });
        TwoHotels? hotels = null;
        try
        {
            var a = await SeedAsync(host, "a", PropertyA, OldKey);
            var b = await SeedAsync(host, "b", PropertyB, HealthyKey);
            hotels = new TwoHotels(host, a, b, remote, logs, host.Client(IsolatedSaasHost.PlatformHost),
                host.Client(a.Domain), host.Client(b.Domain));
            await IsolatedSaasHost.LoginAsync(hotels.Platform, IsolatedSaasHost.PlatformEmail);
            await IsolatedSaasHost.LoginAsync(hotels.HotelA, a.Email);
            await IsolatedSaasHost.LoginAsync(hotels.HotelB, b.Email);
            return hotels;
        }
        catch
        {
            if (hotels is null) await host.DisposeAsync();
            else await hotels.DisposeAsync();
            throw;
        }
    }

    private static async Task TickAsync(IsolatedSaasHost host)
    {
        // One catalog scope and one scope per active hotel finish before the worker is stopped.
        var scopes = new TickScopes(host.Services.GetRequiredService<IServiceScopeFactory>());
        var dispatcher = new TenantJobDispatcher(scopes, host.Services.GetRequiredService<IConfiguration>(), NullLogger<TenantJobDispatcher>.Instance);
        using var worker = new ChannexWorker(dispatcher, NullLogger<ChannexWorker>.Instance);
        await worker.StartAsync(default);
        try { await scopes.Finished.Task.WaitAsync(TimeSpan.FromSeconds(25)); }
        finally { await worker.StopAsync(default); }
    }

    private sealed class TickScopes(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int disposed;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IServiceScope CreateScope() => new CountedScope(inner.CreateScope(), this);
        private void Count() { if (Interlocked.Increment(ref disposed) == 3) Finished.TrySetResult(); }
        private sealed class CountedScope(IServiceScope inner, TickScopes owner) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose() { inner.Dispose(); owner.Count(); }
            public async ValueTask DisposeAsync()
            {
                if (inner is IAsyncDisposable disposable) await disposable.DisposeAsync();
                else inner.Dispose();
                owner.Count();
            }
        }
    }

    private sealed record Hotel(Guid Id, string Domain, string Email);

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, string label, string propertyId, string key)
    {
        var slug = "channex-outage-" + label;
        var name = "Test Oteli " + label.ToUpperInvariant();
        var email = slug + "@example.test";
        var domain = slug + ".localhost";
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var result = await services.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, name, email,
            IsolatedSaasHost.Password, "Sentetik Otel Sahibi");
        var id = result.Tenant.Id;
        var catalog = services.GetRequiredService<TenantCatalogService>();
        var address = await catalog.AddDomainAsync(id, domain);
        await catalog.VerifyDomainAsync(id, address.Id);
        await catalog.SetActiveAsync(id, true);
        var db = services.GetRequiredService<ApplicationDbContext>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var actor = await db.Users.Where(u => u.Email == IsolatedSaasHost.PlatformEmail).Select(u => u.Id).SingleAsync();
        await services.GetRequiredService<TenantSubscriptionService>().UpdateAsync(id,
            new SubscriptionUpdate(today.AddDays(-5), today.AddDays(45), 0m, SubscriptionState.Active, 0, "Synthetic Channex outage test"), actor);
        await services.GetRequiredService<TenantAccessService>().InitializeJobAsync(id);
        var settings = services.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync("setup_completed", "true");
        await settings.SetValueAsync("site_title", name);
        await settings.SetValueAsync(ChannelSourceGuard.IcalSettingKey, "false");
        await services.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
        {
            Enabled = true, ApiKey = key, PropertyId = propertyId, HorizonDays = 3, WebhookSecret = new string('t', 40)
        });
        var tenant = await db.Tenants.SingleAsync(t => t.Id == id);
        tenant.PackageName = TenantPackages.Premium;
        tenant.AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex });
        tenant.ChannexWebhookEnabled = true;
        tenant.ChannexWebhookPropertyId = propertyId;
        tenant.ChannexWebhookCallbackUrl = $"https://{domain}/api/channex/webhook";
        var now = DateTime.UtcNow;
        var connection = new ChannelConnection
        {
            ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = name, ApiBaseUrl = ChannexStagingClient.StagingBaseUrl,
            LastSuccessfulSyncAt = now.AddMinutes(-1),
            Properties = [new ChannelPropertyMapping { PropertyName = name, ExternalPropertyId = propertyId, RoomTypes =
                [new ChannelRoomType { Code = "101", Title = "Standart", ExternalRoomTypeId = "33333333-3333-4333-8333-333333333333",
                    ExternalRatePlanId = "44444444-4444-4444-8444-444444444444", Members = [new ChannelRoomTypeMember { IsActive = true,
                        Room = new Room { RoomCode = "101", Name = "Standart 101", Capacity = 2, BasePrice = 1000m } }] }] }]
        };
        db.ChannelConnections.Add(connection);
        await db.SaveChangesAsync();
        db.ChannexSyncStates.Add(new ChannexSyncState { ChannelConnectionId = connection.Id,
            LastFullPushAt = now, LastReadbackAt = now, LastReadbackStatus = "full", LastFeedPollAt = now });
        await db.SaveChangesAsync();
        await db.ChannelSyncOutbox.ExecuteUpdateAsync(update => update.SetProperty(j => j.Status, ChannelSyncStatus.Completed));
        Assert.True(await services.GetRequiredService<IModuleService>().IsEnabledAsync(ModuleKeys.ChannelChannex));
        return new Hotel(id, domain, email);
    }

    private static async Task<AsyncServiceScope> ScopedAsync(IsolatedSaasHost host, Guid id)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(id);
        return scope;
    }

    private static async Task<DateTime?> SuccessAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await ScopedAsync(host, hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelConnections.AsNoTracking()
            .Select(c => c.LastSuccessfulSyncAt).SingleAsync();
    }

    private static async Task<DateTime> SetSuccessAgeAsync(IsolatedSaasHost host, Hotel hotel, TimeSpan age, bool ageFeed = false)
    {
        await using var scope = await ScopedAsync(host, hotel.Id);
        var stamp = DateTime.UtcNow.Add(-age);
        stamp = stamp.AddTicks(-(stamp.Ticks % TimeSpan.TicksPerSecond));
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.ChannelConnections.ExecuteUpdateAsync(update => update.SetProperty(c => c.LastSuccessfulSyncAt, stamp));
        if (ageFeed) await db.ChannexSyncStates.ExecuteUpdateAsync(update => update.SetProperty(s => s.LastFeedPollAt, stamp));
        return stamp;
    }

    private static async Task AgeNoticeAsync(IsolatedSaasHost host, Hotel hotel, TimeSpan age)
    {
        await using var scope = await ScopedAsync(host, hotel.Id);
        var changed = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelSyncIssues
            .Where(i => i.IssueType == ChannexCycleHealth.OutageIssueType && !i.IsResolved)
            .ExecuteUpdateAsync(update => update.SetProperty(i => i.UpdatedAt, DateTime.UtcNow.Add(-age)));
        Assert.Equal(1, changed);
    }

    private sealed record CycleLog(LogLevel Level, Dictionary<string, object?> Fields);

    private sealed class CycleLogs : ILogger<ChannexRuntime>
    {
        public ConcurrentQueue<CycleLog> Entries { get; } = new();
        public IEnumerable<CycleLog> Errors => Entries.Where(entry => entry.Level == LogLevel.Error);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel) && state is IEnumerable<KeyValuePair<string, object?>> fields)
                Entries.Enqueue(new CycleLog(logLevel, fields.ToDictionary(field => field.Key, field => field.Value)));
        }
    }

    private sealed class NoOpEmail : IEmailService
    {
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);

        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
            => Task.FromResult<(bool, string?)>((true, null));
    }

    private sealed class Stub : HttpMessageHandler
    {
        private const string WebhookId = "eeeeeeee-3333-4333-8333-eeeeeeeeeeee";
        public HttpStatusCode AStatus { get; set; } = HttpStatusCode.Unauthorized;
        public bool RejectNewKeyFeed { get; set; }
        public ConcurrentQueue<(string Key, string Path)> Calls { get; } = new();
        private JsonElement? webhook;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = Assert.Single(request.Headers.GetValues("user-api-key"));
            Assert.Contains(key, new[] { OldKey, NewKey, HealthyKey });
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "", StringComparison.Ordinal);
            Calls.Enqueue((key, path));
            if (path == Feed)
            {
                var expectedProperty = key == HealthyKey ? PropertyB : PropertyA;
                Assert.Contains($"filter[property_id]={expectedProperty}", Uri.UnescapeDataString(request.RequestUri.Query));
                var status = key == OldKey ? AStatus : key == NewKey && RejectNewKeyFeed ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
                return status == HttpStatusCode.OK ? Json(new { data = Array.Empty<object>(), meta = new { limit = 100, total = 0 } })
                    : new HttpResponseMessage(status);
            }
            if (key == NewKey && path == "properties/options")
                return Json(new { data = new[] { new { id = PropertyA, attributes = new { title = "Test Oteli A", currency = "TRY" } } } });
            if (key == NewKey && request.Method == HttpMethod.Get && path == "webhooks")
                return Json(new { data = webhook is { } record ? new object[] { new { id = WebhookId, attributes = record,
                    relationships = new { property = new { data = new { id = PropertyA } } } } } : [], meta = new { total = webhook == null ? 0 : 1 } });
            if (key == NewKey && (request.Method == HttpMethod.Post || request.Method == HttpMethod.Put) && path.StartsWith("webhooks", StringComparison.Ordinal))
            {
                using var data = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                webhook = data.RootElement.GetProperty("webhook").Clone();
                return Json(new { data = new { id = WebhookId } });
            }
            throw new InvalidOperationException($"Unexpected fake Channex request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
    }
}
