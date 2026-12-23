extern alias WebHost;

using System.Net;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using RatesCache = WebHost::IVA.HotelManagement.Web.Services.GuestExchangeRateCache;
using Rates = WebHost::IVA.HotelManagement.Web.Services.GuestExchangeRates;

namespace IVA.HotelManagement.Tests;

public sealed class GuestExchangeRateTests
{
    [Fact]
    public async Task DisabledMissingOptInAndUnresolvedTenantMakeZeroProviderCalls()
    {
        using var handler = new Provider(); using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new RatesCache(new Clients(handler), memory);
        var legacy = Settings(); legacy.Remove(RatesCache.EnabledKey); legacy["exchange_rates_enabled"] = "true";
        Assert.Equal(Rates.Empty, await cache.GetAsync(Guid.NewGuid(), legacy));
        legacy[RatesCache.EnabledKey] = "false";
        Assert.Equal(Rates.Empty, await cache.GetAsync(Guid.NewGuid(), legacy));
        Assert.Equal(Rates.Empty, await cache.GetAsync(Guid.Empty, Settings()));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ConcurrentPageRequestsShareOneHourlyFlightPerTenantAndKey()
    {
        using var handler = new Provider(); using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new Clock(); var cache = new RatesCache(new Clients(handler), memory, clock); var a = Guid.NewGuid(); var b = Guid.NewGuid();
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => cache.GetAsync(a, Settings())));
        Assert.All(results, x => { Assert.Equal(0.025m, x.Usd); Assert.Equal(0.09375m, x.Sar); Assert.Equal(0.0225m, x.Eur); });
        Assert.Equal(1, handler.Calls);
        await cache.GetAsync(b, Settings()); Assert.Equal(2, handler.Calls);
        clock.Now = clock.Now.AddMinutes(59); await cache.GetAsync(a, Settings()); Assert.Equal(2, handler.Calls);
        clock.Now = clock.Now.AddMinutes(2); await cache.GetAsync(a, Settings()); Assert.Equal(3, handler.Calls);
        var otherKey = Settings(); otherKey["exchange_rate_api_key"] = "changed-synthetic-key";
        await cache.GetAsync(a, otherKey); Assert.Equal(4, handler.Calls);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("malformed")]
    [InlineData("error")]
    [InlineData("missing")]
    [InlineData("zero")]
    [InlineData("exception")]
    [InlineData("timeout")]
    public async Task FailureIsEmptyAndNotRetriedForAnHourWithoutStaleFallback(string failure)
    {
        using var handler = new Provider { Mode = failure }; using var memory = new MemoryCache(new MemoryCacheOptions());
        var clock = new Clock(); var cache = new RatesCache(new Clients(handler), memory, clock); var tenant = Guid.NewGuid();
        var settings = Settings(); settings["exchange_rate_usd"] = "99";
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => cache.GetAsync(tenant, settings)));
        Assert.All(results, x => Assert.Equal(Rates.Empty, x)); Assert.Equal(1, handler.Calls);
        handler.Mode = "success"; await cache.GetAsync(tenant, settings); Assert.Equal(1, handler.Calls);
        clock.Now = clock.Now.AddHours(1).AddSeconds(1);
        Assert.Equal(0.025m, (await cache.GetAsync(tenant, settings)).Usd); Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ExplicitManualRatesRemainTenantSpecificAndNeverUseProvider()
    {
        using var handler = new Provider(); using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new RatesCache(new Clients(handler), memory);
        var settings = Settings(); settings["exchange_rate_api_key"] = ""; settings["exchange_rate_usd"] = "0.02";
        settings["exchange_rate_sar"] = "-1"; settings["exchange_rate_eur"] = "NaN";
        Assert.Equal(new Rates(0.02m, 0, 0, ""), await cache.GetAsync(Guid.NewGuid(), settings));
        settings["exchange_rate_usd"] = "0.04";
        Assert.Equal(0.04m, (await cache.GetAsync(Guid.NewGuid(), settings)).Usd);
        Assert.Equal(0, handler.Calls);
    }

    internal static Dictionary<string, string?> Settings() => new()
    { [RatesCache.EnabledKey] = "true", ["exchange_rate_api_key"] = "synthetic-provider-key" };

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    internal sealed class Clients(Provider handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) { Assert.Equal(RatesCache.ClientName, name); return new HttpClient(handler, false); }
    }
    internal sealed class Provider : HttpMessageHandler
    {
        public int Calls; public string Mode = "success";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal("v6.exchangerate-api.com", request.RequestUri!.Host);
            await Task.Delay(30, ct);
            if (Mode == "timeout") await Task.Delay(Timeout.Infinite, ct);
            if (Mode == "exception") throw new HttpRequestException("Synthetic provider failure; secret must not escape");
            var json = Mode switch
            {
                "malformed" => "{", "error" => "{\"result\":\"error\"}", "missing" => "{\"result\":\"success\"}",
                "zero" => "{\"result\":\"success\",\"conversion_rates\":{\"TRY\":0,\"SAR\":3.75,\"EUR\":0.9}}",
                _ => "{\"result\":\"success\",\"conversion_rates\":{\"TRY\":40,\"SAR\":3.75,\"EUR\":0.9}}"
            };
            return new(Mode == "unavailable" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }
}

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GuestFxOffHasNoRequestsAndEnabledHttpUsesOneFlightWhileProviderFailureLeavesPages200()
    {
        using var handler = new GuestExchangeRateTests.Provider(); var clock = new GuestExchangeRateTests.Clock();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
            services.AddSingleton(sp => new RatesCache(new GuestExchangeRateTests.Clients(handler), sp.GetRequiredService<IMemoryCache>(), clock)));
        var a = await HotelAsync(host, "fx-a"); var b = await HotelAsync(host, "fx-b");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            foreach (var v in GuestExchangeRateTests.Settings()) await settings.SetValueAsync(v.Key, v.Value);
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            await settings.SetValueAsync("exchange_rates_enabled", "true"); // Existing tenant's legacy flag is not new opt-in.
            await settings.SetValueAsync("exchange_rate_api_key", "synthetic-other-tenant-key");
        }
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        Assert.Contains("data-exchange-rates-enabled=\"false\"", await IsolatedSaasHost.PageAsync(cb, "/"));
        Assert.Equal(0, (await JsonAsync(cb, "/Admin/ExchangeRate/Rates")).GetProperty("usd").GetDecimal());
        Assert.Equal(0, handler.Calls);
        var html = await IsolatedSaasHost.PageAsync(ca, "/");
        Assert.Contains("data-exchange-rates-enabled=\"true\"", html); Assert.DoesNotContain("synthetic-provider-key", html);
        Assert.Equal(0, handler.Calls); // Page rendering never waits for or starts a provider call.
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => JsonAsync(ca, "/Admin/ExchangeRate/Rates")));
        Assert.All(results, j => Assert.Equal(0.025m, j.GetProperty("usd").GetDecimal())); Assert.Equal(1, handler.Calls);
        clock.Now = clock.Now.AddHours(1).AddSeconds(1); handler.Mode = "unavailable";
        Assert.Equal(0, (await JsonAsync(ca, "/Admin/ExchangeRate/Rates")).GetProperty("usd").GetDecimal());
        await IsolatedSaasHost.PageAsync(ca, "/"); Assert.Equal(2, handler.Calls);
        await EvidenceAsync("guest-fx", new { existingTenantsDefaultOffWithoutMigration = true, pageDoesNotWaitForProvider = true,
            concurrentRequests = 20, providerRequestsForConcurrentBatch = 1, providerFailurePage200AndEmptyRates = true, tenants = 2 });
    }
}
