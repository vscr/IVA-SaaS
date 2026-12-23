using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A10CompatibilityFallbackAndDatabaseOverrideRunButOtherTenantCannotInheritGlobalKey() =>
        WithPostgresAsync(async (provider, handler, _) =>
        {
            var legacyId = SingleTenantCompatibility.TenantId;
            var config = provider.GetRequiredService<IConfiguration>();
            config["Tenancy:EnableMultiTenantHosting"] = "false";
            config["Channex:ApiKey"] = "global-legacy-key";
            config["Channex:PropertyId"] = PropertyId;
            config["Channex:Environment"] = "Staging";
            config["Channex:TimeZoneId"] = "Europe/Istanbul";
            config["Channex:HorizonDays"] = "90";
            config["Channex:WebhookSecret"] = new string('g', 40);
            await using (var seed = provider.CreateAsyncScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                foreach (var id in new[] { legacyId, TenantId })
                    db.Tenants.Add(new Tenant { Id = id, Slug = id == legacyId ? "legacy" : "second",
                        Name = "Hotel", IsActive = true, AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.ChannelChannex }),
                        ChannexWebhookEnabled = true, ChannexWebhookPropertyId = PropertyId });
                await db.SaveChangesAsync();
            }
            await using (var seed = await TenantScopeAsync(provider, legacyId))
            {
                var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                    DisplayName = "Channex Staging", ApiBaseUrl = ChannexStagingClient.StagingBaseUrl,
                    Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Hotel",
                        RoomTypes = [new ChannelRoomType { Code = "empty", Title = "Empty", IsActive = true }] }] };
                db.ChannelConnections.Add(connection);
                await db.SaveChangesAsync();
                db.ChannexSyncStates.Add(new ChannexSyncState { ChannelConnectionId = connection.Id,
                    LastReadbackAt = DateTime.UtcNow, LastReadbackStatus = "full" });
                await db.SaveChangesAsync();
                Assert.False(await db.TenantIntegrationCredentials.AnyAsync());
            }
            handler.BeforeResponse = (request, _) =>
            {
                object body = request.RequestUri!.AbsolutePath.EndsWith("/properties/options", StringComparison.Ordinal)
                    ? new { data = new[] { new { id = PropertyId, attributes = new { title = "Hotel", currency = "TRY" } } } }
                    : new { data = Array.Empty<object>(), meta = new { total = 0, limit = 100 } };
                return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(JsonSerializer.Serialize(body)) });
            };

            await using (var fallback = await TenantScopeAsync(provider, legacyId))
            {
                var options = R1A10Options(fallback.ServiceProvider);
                Assert.Equal("global-legacy-key", options.ApiKey);
                await Guard(fallback.ServiceProvider).EnsureActiveAsync(options, default);
                await R1A10Runtime(fallback.ServiceProvider, options).RunAsync(default);
                var state = await fallback.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                    .ChannexSyncStates.SingleAsync();
                Assert.NotNull(state.LastFeedPollAt);
            }
            Assert.Contains(handler.Requests, r => r.Path.Contains($"filter[property_id]={PropertyId}", StringComparison.OrdinalIgnoreCase));
            Assert.All(handler.Requests, r => Assert.Equal("global-legacy-key", r.Key));

            await using (var save = await TenantScopeAsync(provider, legacyId))
                await save.ServiceProvider.GetRequiredService<TenantIntegrationStore>().SaveChannexPlatformSettingsAsync(new ChannexOptions
                { ApiKey = "database-key", PropertyId = PropertyId, Environment = ChannexEnvironment.Staging,
                    TimeZoneId = "Europe/Istanbul", HorizonDays = 90, WebhookSecret = new string('d', 40) });
            config["Channex:ApiKey"] = "wrong-global-key";
            config["Channex:PropertyId"] = "55555555-5555-4555-8555-555555555555";
            handler.Requests.Clear();
            await using (var saved = await TenantScopeAsync(provider, legacyId))
            {
                var options = R1A10Options(saved.ServiceProvider);
                Assert.Equal(("database-key", PropertyId), (options.ApiKey, options.PropertyId));
                await Guard(saved.ServiceProvider).EnsureActiveAsync(options, default);
                await R1A10Runtime(saved.ServiceProvider, options).RunAsync(default);
            }
            Assert.Contains(handler.Requests, r => r.Path.Contains($"filter[property_id]={PropertyId}", StringComparison.OrdinalIgnoreCase));
            Assert.All(handler.Requests, r => Assert.Equal("database-key", r.Key));

            config["Tenancy:EnableMultiTenantHosting"] = "true";
            handler.Requests.Clear();
            await using (var other = await TenantScopeAsync(provider, TenantId))
            {
                var options = R1A10Options(other.ServiceProvider);
                Assert.Empty(options.ApiKey);
                await Assert.ThrowsAsync<ChannexStagingException>(() => Guard(other.ServiceProvider).EnsureActiveAsync(options, default));
                await Assert.ThrowsAsync<ChannexStagingException>(() => R1A10Runtime(other.ServiceProvider, options).RunAsync(default));
            }
            Assert.Empty(handler.Requests);
        });

    private static ChannexOptions R1A10Options(IServiceProvider services) =>
        services.GetRequiredService<TenantIntegrationStore>().ResolveChannexOptions(
            services.GetRequiredService<IConfiguration>(), services.GetRequiredService<ITenantContext>());

    private static ChannexRuntime R1A10Runtime(IServiceProvider services, ChannexOptions options)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var client = services.GetRequiredService<ChannexStagingClient>();
        var context = services.GetRequiredService<ITenantContext>();
        var sync = new ChannexSyncService(db, client, Options.Create(options));
        var bookings = new ChannexBookingService(db, client, services.GetRequiredService<IDataProtectionProvider>(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), context));
        return new ChannexRuntime(db, sync, bookings, client, Guard(services));
    }
}
