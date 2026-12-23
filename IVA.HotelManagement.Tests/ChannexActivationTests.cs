using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// The single per-tenant Channex activation flow: one control grants the module, verifies setup and manages
// the remote webhook. There is no global deployment switch and no separate tenant connection toggle.
public sealed class ChannexActivationTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private const string PropertyId = "11111111-1111-4111-8111-111111111111";
    private const string WebhookId = "22222222-2222-4222-8222-222222222222";

    [Fact]
    public async Task EnableIsIdempotentGrantsModuleAndTenantSaveCannotReplaceSecretOrActivation()
    {
        var handler = new Handler();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using var platformScope = provider.CreateAsyncScope();
        var manager = platformScope.ServiceProvider.GetRequiredService<ChannexActivationService>();

        var first = await manager.EnableAsync(TenantId);
        var second = await manager.EnableAsync(TenantId);

        Assert.Equal(ChannexActivationState.Active, first.State);
        Assert.Equal(ChannexActivationState.Active, second.State);
        Assert.Equal(1, handler.Creates);           // double activation never creates a duplicate webhook
        Assert.Equal(1, handler.ActiveUpdates);
        string secret;
        await using (var tenantScope = provider.CreateAsyncScope())
        {
            await tenantScope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(TenantId);
            var store = tenantScope.ServiceProvider.GetRequiredService<TenantIntegrationStore>();
            secret = store.Read<ChannexOptions>("Channex")!.WebhookSecret;
            Assert.True(secret.Length >= 32);
            await store.SaveChannexTenantSettingsAsync(new ChannexOptions
            {
                Enabled = true, ApiKey = "changed-api-key", PropertyId = PropertyId,
                TimeZoneId = "Europe/Istanbul", HorizonDays = 60, WebhookSecret = "attacker-controlled-secret-that-is-long"
            });
            Assert.Equal(secret, store.Read<ChannexOptions>("Channex")!.WebhookSecret);
        }
        await using (var verify = provider.CreateAsyncScope())
        {
            var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Id == TenantId);
            Assert.True(tenant.ChannexWebhookEnabled);
            Assert.Contains(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
            Assert.Equal(WebhookId, tenant.ChannexWebhookExternalId);
            Assert.Equal("https://hotel.example.test/api/channex/webhook", tenant.ChannexWebhookCallbackUrl);
        }
    }

    [Fact]
    public async Task DisableRevokesModuleStopsLocallyAndRemoteFailureIsRetryable()
    {
        var handler = new Handler();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using var platformScope = provider.CreateAsyncScope();
        var manager = platformScope.ServiceProvider.GetRequiredService<ChannexActivationService>();
        await manager.EnableAsync(TenantId);

        handler.FailDisable = true;
        var failed = await manager.DisableAsync(TenantId);

        Assert.Equal(ChannexActivationState.Off, failed.State);         // local stop is authoritative
        await using (var verify = provider.CreateAsyncScope())
        {
            var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Id == TenantId);
            Assert.False(tenant.ChannexWebhookEnabled);
            Assert.DoesNotContain(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
            Assert.NotNull(tenant.ChannexWebhookLastError);            // remote close failed, surfaced for retry
            Assert.Equal(WebhookId, tenant.ChannexWebhookExternalId);  // kept so a retry can close it
        }

        handler.FailDisable = false;
        var retried = await manager.DisableAsync(TenantId);            // retry succeeds remotely
        Assert.Equal(ChannexActivationState.Off, retried.State);
        Assert.Null(retried.LastError);
    }

    // The remote key is dead, so the remote close can never succeed: the operator deletes the webhook in the Channex
    // panel and marks it here. Refused while the channel is on or unconfirmed; confirmed clears only the local record.
    [Fact]
    public async Task RemoteWebhookDeletedByHandIsRefusedWhileOpenOrUnconfirmedAndNeverCallsChannex()
    {
        var handler = new Handler();
        await using var provider = Services(handler);
        await SeedAsync(provider);
        await using var platformScope = provider.CreateAsyncScope();
        var manager = platformScope.ServiceProvider.GetRequiredService<ChannexActivationService>();
        await manager.EnableAsync(TenantId);

        // Module granted and webhook active: refused.
        var open = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForgetRemoteWebhookAsync(TenantId, true, "operator"));
        Assert.Contains("Channex açıkken", open.Message);

        handler.FailDisable = true;
        await manager.DisableAsync(TenantId);                 // local stop, remote record kept (remote close failed)
        Assert.Equal(WebhookId, await ExternalIdAsync(provider));

        // Webhook still enabled without the module (inconsistent state) is refused too.
        await SetEnabledAsync(provider, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForgetRemoteWebhookAsync(TenantId, true, "operator"));
        await SetEnabledAsync(provider, false);

        var unconfirmed = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForgetRemoteWebhookAsync(TenantId, false, "operator"));
        Assert.Contains("onaylayın", unconfirmed.Message);
        Assert.Equal(WebhookId, await ExternalIdAsync(provider));

        var requests = handler.Requests;
        var status = await manager.ForgetRemoteWebhookAsync(TenantId, true, "operator");
        Assert.Equal(requests, handler.Requests);             // Channex was not called
        Assert.Equal(ChannexActivationState.Off, status.State);
        Assert.False(status.RemoteRecordPresent);
        Assert.Null(status.LastError);
        await using (var verify = provider.CreateAsyncScope())
        {
            var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Id == TenantId);
            Assert.Null(tenant.ChannexWebhookExternalId);
            Assert.Null(tenant.ChannexWebhookPropertyId);
            Assert.Null(tenant.ChannexWebhookCallbackUrl);
            Assert.Null(tenant.ChannexWebhookLastError);
            Assert.False(tenant.ChannexWebhookEnabled);
        }

        // Nothing left to forget.
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.ForgetRemoteWebhookAsync(TenantId, true, "operator"));
    }

    private static async Task<string?> ExternalIdAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Id == TenantId))
            .ChannexWebhookExternalId;
    }

    private static async Task SetEnabledAsync(ServiceProvider provider, bool enabled)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.Tenants.SingleAsync(t => t.Id == TenantId)).ChannexWebhookEnabled = enabled;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task EnableWithMissingPrerequisitesTurnsControlOnButDoesNotCallChannex()
    {
        var handler = new Handler();
        await using var provider = Services(handler);
        await using (var seed = provider.CreateAsyncScope())
        {
            seed.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.Add(new Tenant
            {
                Id = TenantId, Slug = "incomplete", Name = "Incomplete", IsActive = false
            });
            await seed.ServiceProvider.GetRequiredService<ApplicationDbContext>().SaveChangesAsync();
        }
        await using var scope = provider.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<ChannexActivationService>();

        var before = await manager.GetStatusAsync(TenantId);
        var after = await manager.EnableAsync(TenantId);

        Assert.Equal(ChannexActivationState.Off, before.State);
        Assert.Contains(before.Missing, x => x.Contains("aktif", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(before.Missing, x => x.Contains("domain", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(before.Missing, x => x.Contains("modül", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(before.Missing, x => x.Contains("bağlant", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(ChannexActivationState.SetupPending, after.State);  // control on, waiting for prerequisites
        Assert.Equal(0, handler.Creates);                               // Channex was never called
        await using var verify = provider.CreateAsyncScope();
        var tenant = await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Tenants.SingleAsync(t => t.Id == TenantId);
        Assert.Contains(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
        Assert.False(tenant.ChannexWebhookEnabled);
    }

    [Fact]
    public void MutationActionsArePlatformOwnerAndAntiforgeryProtected()
    {
        Assert.True(Attribute.IsDefined(typeof(PlatformController), typeof(IVA.HotelManagement.Web.Infrastructure.PlatformOwnerAttribute)));
        foreach (var action in new[] { nameof(PlatformController.SaveChannexConnection), nameof(PlatformController.TestChannexConnection),
                     nameof(PlatformController.DisableChannex), nameof(PlatformController.ChannexRemoteDeleted) })
        {
            var method = typeof(PlatformController).GetMethod(action)!;
            Assert.NotNull(Attribute.GetCustomAttribute(method, typeof(HttpPostAttribute)));
            Assert.NotNull(Attribute.GetCustomAttribute(method, typeof(ValidateAntiForgeryTokenAttribute)));
        }
        // Neither the platform secret nor a tenant on/off toggle can be posted from the browser.
        Assert.Null(typeof(IVA.HotelManagement.Web.Models.ChannexConnectViewModel).GetProperty("WebhookSecret"));
        Assert.Null(typeof(IVA.HotelManagement.Web.Models.ChannexConnectViewModel).GetProperty("Enabled"));
    }

    private static ServiceProvider Services(Handler handler)
    {
        var databaseName = Guid.NewGuid().ToString("N");
        // Deliberately no "Channex:Enabled": activation must be independent of any global switch.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tenancy:EnableMultiTenantHosting"] = "true"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddDbContext<ApplicationDbContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddScoped<TenantContext>();
        services.AddScoped<Core.Interfaces.ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<TenantAccessService>();
        services.AddScoped<TenantIntegrationStore>();
        services.AddScoped(_ => new ChannexStagingClient(new HttpClient(handler)));
        services.AddScoped<ChannexWebhookRemoteService>();
        services.AddScoped<ChannexActivationService>();
        return services.BuildServiceProvider();
    }

    private static async Task SeedAsync(ServiceProvider provider)
    {
        await using (var seed = provider.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Tenants.Add(new Tenant
            {
                Id = TenantId, Slug = "hotel", Name = "Hotel", IsActive = true,
                AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex }),
                Domains = [new TenantDomain { Host = "hotel.example.test", IsPrimary = true, VerifiedAt = DateTime.UtcNow }]
            });
            await db.SaveChangesAsync();
        }
        await using var tenant = provider.CreateAsyncScope();
        await tenant.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(TenantId);
        await tenant.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
        {
            Enabled = true, ApiKey = "api-key", PropertyId = PropertyId,
            TimeZoneId = "Europe/Istanbul", HorizonDays = 90
        });
    }

    private sealed class Handler : HttpMessageHandler
    {
        public int Creates { get; private set; }
        public int ActiveUpdates { get; private set; }
        public bool FailDisable { get; set; }
        private bool exists;
        private bool active;
        private string callback = "";
        private string property = PropertyId;
        private string marker = TenantId.ToString("N");

        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var path = request.RequestUri!.PathAndQuery.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get && path == "properties/options")
                return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Hotel", currency = "TRY" } } } });
            if (request.Method == HttpMethod.Get && path.StartsWith("webhooks?", StringComparison.Ordinal))
            {
                var data = exists
                    ? new object[] { new {
                        type = "webhook", id = WebhookId,
                        attributes = new { callback_url = callback, event_mask = "booking", is_active = active,
                            request_params = new Dictionary<string, string> { [ChannexWebhookRemoteService.ManagedTenantParameter] = marker } },
                        relationships = new { property = new { data = new { type = "property", id = property } } }
                    } }
                    : [];
                return Json(new { data, meta = new { page = 1, limit = 100, total = data.Length } });
            }
            if (request.Method == HttpMethod.Post && path == "webhooks")
            {
                Creates++;
                await ApplyAsync(request, ct);
                exists = true;
                return Json(new { data = new { type = "webhook", id = WebhookId } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path == $"webhooks/{WebhookId}")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var wantsActive = body.RootElement.GetProperty("webhook").GetProperty("is_active").GetBoolean();
                if (!wantsActive && FailDisable)
                    return Json(new { errors = new { code = "temporary_error" } }, HttpStatusCode.ServiceUnavailable);
                if (wantsActive) ActiveUpdates++;
                await ApplyAsync(request, ct);
                return Json(new { data = new { type = "webhook", id = WebhookId } });
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private async Task ApplyAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var webhook = body.RootElement.GetProperty("webhook");
            property = webhook.GetProperty("property_id").GetString()!;
            callback = webhook.GetProperty("callback_url").GetString()!;
            active = webhook.GetProperty("is_active").GetBoolean();
            marker = webhook.GetProperty("request_params")
                .GetProperty(ChannexWebhookRemoteService.ManagedTenantParameter).GetString()!;
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
