using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

// B6: Channex environment is Staging or Production only; switching is an explicit, confirmed re-setup with the new
// environment's key. Queued jobs and the webhook binding of the old environment never reach the new one.
public sealed partial class ChannexEnvironmentTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private const string PropertyId = "11111111-1111-4111-8111-111111111111";
    private const string OldWebhookId = "99999999-9999-4999-8999-999999999999";
    private const string NewWebhookId = "22222222-2222-4222-8222-222222222222";
    private const string StagingKey = "old-staging-key";
    private const string ProductionKey = "new-production-key";
    private const string KeyRequired = "Ortam değiştirirken yeni ortamın API anahtarını girin; kayıtlı anahtar başka ortama gönderilmez.";
    private const string ConfirmRequired = "Ortam değişikliğini onaylayın: mevcut Channex kurulumu durdurulur ve yeni ortamda yeniden yapılır.";
    private const string InvalidEnvironment = "Channex ortamı yalnız Staging veya Production olabilir.";

    // ---------- AT-B6-1 ----------
    [Theory]
    [InlineData(5)]
    [InlineData(-1)]
    [InlineData(2)]
    public void ValidateRejectsUnknownEnvironment(int value)
    {
        var options = new ChannexOptions { ApiKey = "k", PropertyId = PropertyId, Environment = (ChannexEnvironment)value };
        Assert.Equal(InvalidEnvironment, Assert.Throws<ChannexStagingException>(options.Validate).Message);
        Assert.ThrowsAny<Exception>(() => ChannexStagingClient.BaseUrlFor((ChannexEnvironment)value));
    }

    [Fact]
    public void OnlyTheTwoFixedHostsExist()
    {
        Assert.Equal("https://staging.channex.io/api/v1/", ChannexStagingClient.BaseUrlFor(ChannexEnvironment.Staging));
        Assert.Equal("https://app.channex.io/api/v1/", ChannexStagingClient.BaseUrlFor(ChannexEnvironment.Production));
        Assert.Equal(ChannexEnvironment.Staging, new ChannexOptions().Environment);
        new ChannexOptions { ApiKey = "k", PropertyId = PropertyId, Environment = ChannexEnvironment.Production }.Validate();
    }

    // ---------- AT-B6-3 ----------
    [Theory]
    [InlineData(ChannexEnvironment.Production, "", true, KeyRequired)]
    [InlineData(ChannexEnvironment.Production, "   ", true, KeyRequired)]
    [InlineData(ChannexEnvironment.Production, "onaysiz-test", false, ConfirmRequired)]
    [InlineData((ChannexEnvironment)5, "", false, InvalidEnvironment)]
    public async Task RefusedSwitchChangesNothingAndCallsNoOne(ChannexEnvironment environment, string key, bool confirm, string expected)
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        var result = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(environment, key, confirm));

        Assert.Equal(expected, result.Error);
        Assert.Empty(handler.Requests);
        await AssertUnchangedAsync(provider);
    }

    [Theory]
    [InlineData(ChannexEnvironment.Production, "", KeyRequired)]
    [InlineData((ChannexEnvironment)5, "x", InvalidEnvironment)]
    public async Task RefusedTestConnectionCallsNoOne(ChannexEnvironment environment, string key, string expected)
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        var result = await provider.GetRequiredService<ChannexActivationService>().TestConnectionAsync(TenantId, Model(environment, key, false));

        Assert.Equal(expected, result.Error);
        Assert.Empty(handler.Requests);
        await AssertUnchangedAsync(provider);
    }

    [Fact]
    public async Task StagingTestConnectionWithSavedKeyStaysOnStaging()
    {
        var handler = new Recorder();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        var result = await provider.GetRequiredService<ChannexActivationService>().TestConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "", false));

        Assert.Equal("Bağlantı başarılı: API anahtarı geçerli ve Property ID hesapta bulundu.", result.Message);
        Assert.Equal(PropertyId, Assert.Single(result.Properties).Id);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(("staging.channex.io", StagingKey), (request.Host, request.Key));
        await AssertUnchangedAsync(provider);
    }

    // ---------- AT-B6-2 / AT2-H2-1 ----------
    // PostgreSQL: the real path with the session advisory lock (ChannexDatabaseLock) and one transaction.
    [TenantDataIsolationTests.LocalSqlFact]
    public Task ConfirmedSwitchClosesOldWorkAndTalksOnlyToProductionWithTheNewKey() =>
        WithPostgresAsync((provider, handler, _) => ConfirmedSwitchScenarioAsync(provider, handler));

    // ---------- AT2-H2-2 ----------
    // Saving the new settings fails after the old webhook/queue were reset in the same transaction: all of it rolls back.
    [TenantDataIsolationTests.LocalSqlFact]
    public Task FailedSettingsSaveRollsTheWholeSwitchBack() => WithPostgresAsync(async (provider, handler, protection) =>
    {
        await SeedAsync(provider);
        protection.FailProtect = true;
        var failed = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Production, ProductionKey, true));
        Assert.Equal("İşlem tamamlanamadı.", failed.Error);
        protection.FailProtect = false;
        Assert.Empty(handler.Requests);
        await AssertUnchangedAsync(provider);
    });

    // ---------- AT2-H2-3 ----------
    [TenantDataIsolationTests.LocalSqlFact]
    public Task SwitchIsRefusedWhileAnotherChannexOperationHoldsTheLock() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using (var holderScope = await TenantScopeAsync(provider))
        {
            await using var gate = new ChannexDatabaseLock(holderScope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
            await gate.AcquireAsync(default);
            var busy = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Production, ProductionKey, true));
            Assert.Equal("Başka bir Channex işlemi çalışıyor. Kısa süre sonra tekrar deneyin.", busy.Error);
            Assert.Empty(handler.Requests);
            await AssertUnchangedAsync(provider);
        }
        // Lock released: the same request now succeeds and only production is called with the new key.
        var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Production, ProductionKey, true));
        Assert.Null(saved.Error);
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r => Assert.Equal(("app.channex.io", ProductionKey), (r.Host, r.Key)));
    });

    private static async Task WithPostgresAsync(Func<ServiceProvider, Recorder, SwitchableProtection, Task> test,
        bool withTenantFallback = false, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptors = null)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var handler = new Recorder();
        var protection = new SwitchableProtection();
        await using var provider = Services(handler, database, protection, withTenantFallback, interceptors);
        await using (var migrate = provider.CreateAsyncScope())
            await migrate.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.MigrateAsync();
        try { await test(provider, handler, protection); }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            Npgsql.NpgsqlConnection.ClearAllPools();
            await using var drop = provider.CreateAsyncScope();
            await drop.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureDeletedAsync();
        }
    }

    // Wraps one real key ring; Protect can be made to fail (e.g. a broken key store) while Unprotect keeps working.
    private sealed class SwitchableProtection : IDataProtectionProvider
    {
        private readonly IDataProtectionProvider inner = new EphemeralDataProtectionProvider();
        public bool FailProtect { get; set; }
        public IDataProtector CreateProtector(string purpose) => new Protector(inner.CreateProtector(purpose), this);
        private sealed class Protector(IDataProtector inner, SwitchableProtection owner) : IDataProtector
        {
            public IDataProtector CreateProtector(string purpose) => new Protector(inner.CreateProtector(purpose), owner);
            public byte[] Protect(byte[] plaintext) => owner.FailProtect
                ? throw new System.Security.Cryptography.CryptographicException("key ring unavailable") : inner.Protect(plaintext);
            public byte[] Unprotect(byte[] protectedData) => inner.Unprotect(protectedData);
        }
    }

    private static async Task ConfirmedSwitchScenarioAsync(ServiceProvider provider, Recorder handler)
    {
        await SeedAsync(provider);
        var result = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Production, ProductionKey, true));
        Assert.Null(result.Error);

        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, r => Assert.Equal(("app.channex.io", ProductionKey), (r.Host, r.Key)));
        await using var verify = await TenantScopeAsync(provider);
        var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var jobs = await db.ChannelSyncOutbox.ToListAsync();
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs, j =>
        {
            Assert.Equal(ChannelSyncStatus.Completed, j.Status);
            Assert.Equal("Channex ortamı değişti; iş gönderilmeden kapatıldı.", j.LastError);
            Assert.Equal(0, j.AttemptCount); // closed, never sent
        });
        var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        Assert.NotEqual(OldWebhookId, tenant.ChannexWebhookExternalId); // old environment's binding forgotten
        var saved = verify.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        Assert.Equal((ChannexEnvironment.Production, ProductionKey), (saved.Environment, saved.ApiKey));
        Assert.NotEqual(new string('s', 40), saved.WebhookSecret);
        Assert.False(IVA.HotelManagement.Web.Controllers.Api.ChannexWebhookController.SecretMatches(
            new string('s', 40), saved.WebhookSecret));

        // Production lookups never see the staging connection's remote ids.
        handler.Requests.Clear();
        var production = new ChannexSyncService(db, verify.ServiceProvider.GetRequiredService<ChannexStagingClient>(), Options.Create(saved));
        var connection = await production.ConnectionAsync(default);
        Assert.Equal(ChannexStagingClient.ProductionBaseUrl, connection.ApiBaseUrl);
        Assert.Empty(await db.ChannelRoomTypes.Where(t => t.ChannelPropertyMapping.ChannelConnectionId == connection.Id).ToListAsync());
        Assert.All(handler.Requests, r => Assert.Equal(("app.channex.io", ProductionKey), (r.Host, r.Key)));
    }

    // ---------- helpers ----------
    private static ChannexConnectViewModel Model(ChannexEnvironment environment, string key, bool confirm,
        string? propertyId = null) => new()
    {
        Environment = environment, ApiKey = key, PropertyId = propertyId ?? PropertyId, ConfirmEnvironmentChange = confirm,
        TimeZoneId = "Europe/Istanbul", HorizonDays = 90
    };

    private static async Task AssertUnchangedAsync(ServiceProvider provider)
    {
        await using var scope = await TenantScopeAsync(provider);
        var saved = scope.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        Assert.Equal((ChannexEnvironment.Staging, StagingKey), (saved.Environment, saved.ApiKey));
        Assert.Equal(new string('s', 40), saved.WebhookSecret);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.All(await db.ChannelSyncOutbox.ToListAsync(), j => Assert.Equal(ChannelSyncStatus.Pending, j.Status));
        var tenant = await db.Tenants.SingleAsync(t => t.Id == TenantId);
        Assert.True(tenant.ChannexWebhookEnabled);
        Assert.Equal(OldWebhookId, tenant.ChannexWebhookExternalId);
    }

    private static ChannexController Controller(IServiceProvider services)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var store = services.GetRequiredService<TenantIntegrationStore>();
        var client = services.GetRequiredService<ChannexStagingClient>();
        var sync = new ChannexSyncService(db, client, Options.Create(store.Read<ChannexOptions>("Channex")!));
        var bookings = new ChannexBookingService(db, client, new EphemeralDataProtectionProvider(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), services.GetRequiredService<Core.Interfaces.ITenantContext>()));
        var http = new DefaultHttpContext();
        var guard = new ChannexRuntimeGuard(db, store, services.GetRequiredService<IConfiguration>(),
            services.GetRequiredService<Core.Interfaces.ITenantContext>());
        return new ChannexController(db, sync, new ChannexRuntime(db, sync, bookings, client, guard), bookings, store,
            new ChannexReadbackDetailsCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()),
                services.GetRequiredService<Core.Interfaces.ITenantContext>())))
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(ServiceProvider provider, Guid? tenantId = null)
    {
        var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId ?? TenantId);
        return scope;
    }

    private static ServiceProvider Services(Recorder handler, string? postgresDatabase = null,
        IDataProtectionProvider? protection = null, bool withTenantFallback = false,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptors = null)
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var settings = new Dictionary<string, string?>
        {
            ["Tenancy:EnableMultiTenantHosting"] = "true"
        };
        if (withTenantFallback)
        {
            settings[$"TenantIntegrations:{TenantId:D}:Channex:ApiKey"] = "fallback-key";
            settings[$"TenantIntegrations:{TenantId:D}:Channex:PropertyId"] = PropertyId;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IDataProtectionProvider>(protection ?? new EphemeralDataProtectionProvider());
        if (postgresDatabase != null)
            services.AddDbContext<ApplicationDbContext>(o =>
            {
                o.UseNpgsql($"Host=localhost;Database={postgresDatabase};Username=postgres;Password=postgres");
                if (interceptors != null) o.AddInterceptors(interceptors);
            });
        else
            services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(databaseName)
                .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<TenantContext>();
        services.AddScoped<Core.Interfaces.ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<TenantAccessService>();
        services.AddScoped<TenantIntegrationStore>();
        services.AddScoped(_ => new ChannexStagingClient(new HttpClient(handler)));
        services.AddScoped<ChannexWebhookRemoteService>();
        services.AddScoped<ChannexActivationService>();
        services.AddScoped<Core.Interfaces.ISiteSettingService, Application.Services.SiteSettingService>();
        return services.BuildServiceProvider();
    }

    // A tenant active on Staging: saved staging key, a staging connection with remote ids, pending jobs, a webhook.
    private static async Task SeedAsync(ServiceProvider provider)
    {
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Tenants.Add(new Tenant
            {
                Id = TenantId, Slug = "hotel", Name = "Hotel", IsActive = true,
                AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex }),
                Domains = [new TenantDomain { Host = "hotel.example.test", IsPrimary = true, VerifiedAt = DateTime.UtcNow }],
                ChannexWebhookEnabled = true, ChannexWebhookExternalId = OldWebhookId, ChannexWebhookPropertyId = PropertyId,
                ChannexWebhookCallbackUrl = "https://hotel.example.test/api/channex/webhook"
            });
            await db.SaveChangesAsync();
        }
        await using var tenant = await TenantScopeAsync(provider);
        await tenant.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
        {
            Enabled = true, ApiKey = StagingKey, PropertyId = PropertyId, Environment = ChannexEnvironment.Staging,
            TimeZoneId = "Europe/Istanbul", HorizonDays = 90, WebhookSecret = new string('s', 40)
        });
        var tdb = tenant.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var connection = new ChannelConnection
        {
            ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Channex Staging", ApiBaseUrl = ChannexStagingClient.StagingBaseUrl,
            Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Hotel",
                RoomTypes = [new ChannelRoomType { Code = "101", Title = "Standart", ExternalRoomTypeId = "33333333-3333-4333-8333-333333333333",
                    ExternalRatePlanId = "44444444-4444-4444-8444-444444444444", RatePlanDisplayName = "IVA STANDARD 101", IsActive = true }] }]
        };
        tdb.ChannelConnections.Add(connection);
        await tdb.SaveChangesAsync();
        foreach (var operation in new[] { ChannelSyncOperation.Availability, ChannelSyncOperation.RatesAndRestrictions })
            tdb.ChannelSyncOutbox.Add(new ChannelSyncOutbox { ChannelConnectionId = connection.Id, Operation = operation,
                IdempotencyKey = "channex:" + Guid.NewGuid().ToString("N"), PayloadJson = "{}", AvailableAt = DateTime.UtcNow });
        await tdb.SaveChangesAsync();
    }

    // Records host + key of every Channex call and answers like a minimal Channex account (property, webhooks).
    private sealed class Recorder : HttpMessageHandler
    {
        public List<(string Host, string Key, string Path)> Requests { get; } = new();
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? BeforeResponse { get; set; }
        private bool exists;
        private string callback = "", property = PropertyId, marker = "";
        private bool active;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery.Replace("/api/v1/", "");
            lock (Requests) Requests.Add((request.RequestUri.Host, request.Headers.GetValues("user-api-key").Single(), path));
            if (BeforeResponse != null && await BeforeResponse(request, ct) is { } response) return response;
            if (request.Method == HttpMethod.Get && path == "properties/options")
                return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Hotel", currency = "TRY" } } } });
            if (request.Method == HttpMethod.Get && path.StartsWith("webhooks?", StringComparison.Ordinal))
            {
                var data = exists
                    ? new object[] { new { type = "webhook", id = NewWebhookId,
                        attributes = new { callback_url = callback, event_mask = "booking", is_active = active,
                            request_params = new Dictionary<string, string> { [ChannexWebhookRemoteService.ManagedTenantParameter] = marker } },
                        relationships = new { property = new { data = new { type = "property", id = property } } } } }
                    : [];
                return Json(new { data, meta = new { page = 1, limit = 100, total = data.Length } });
            }
            if ((request.Method == HttpMethod.Post && path == "webhooks") || (request.Method == HttpMethod.Put && path == $"webhooks/{NewWebhookId}"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var webhook = body.RootElement.GetProperty("webhook");
                property = webhook.GetProperty("property_id").GetString()!;
                callback = webhook.GetProperty("callback_url").GetString()!;
                active = webhook.GetProperty("is_active").GetBoolean();
                marker = webhook.GetProperty("request_params").GetProperty(ChannexWebhookRemoteService.ManagedTenantParameter).GetString()!;
                exists = true;
                return Json(new { data = new { type = "webhook", id = NewWebhookId } }, request.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
