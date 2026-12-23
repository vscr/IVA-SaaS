extern alias WebHost;

using System.Net;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Xunit;
using RatesCache = WebHost::IVA.HotelManagement.Web.Services.GuestExchangeRateCache;
using Rates = WebHost::IVA.HotelManagement.Web.Services.GuestExchangeRates;

namespace IVA.HotelManagement.Tests;

// Panel sadeleştirme (16.11.2026): iCal tek genel senkron limiti, döviz kuru anahtarı biçimi ve sağlayıcı eşlemesi
// (otel bazlı anahtar: ExchangeRateHotelKeyTests, ExchangeRateHotelKeyHttpTests).
public sealed class PanelCleanupTests
{
    // ---------- iCal senkron limiti ----------

    [Theory]
    [InlineData(null, null, null, 6)]          // hiç ayar yok: varsayılan
    [InlineData(null, "2", "9", 9)]            // genel yok: eski değerlerin en genişi
    [InlineData(null, "12", null, 12)]
    [InlineData(null, "abc", "3", 3)]          // bozuk eski değer yok sayılır
    [InlineData(null, "40", "1", 24)]          // sınır
    [InlineData("4", "2", "12", 4)]            // genel varsa eskiler okunmaz
    [InlineData("0", "12", "12", 1)]
    [InlineData("99", null, null, 24)]
    [InlineData("x", "5", null, 5)]            // bozuk genel değer: eskilerden türetilir
    public void IcalSyncWindowReadsGeneralKeyOrDerivesFromLegacyKeys(string? general, string? airbnb, string? booking, int expected)
    {
        var settings = new Dictionary<string, string?>();
        if (general != null) settings[IcalSyncWindow.SettingKey] = general;
        if (airbnb != null) settings["ical_airbnb_sync_months"] = airbnb;
        if (booking != null) settings["ical_booking_sync_months"] = booking;
        Assert.Equal(expected, IcalSyncWindow.FromSettings(settings));
    }

    // ---------- Döviz kuru anahtarı ----------

    [Theory]
    [InlineData(null, false)]
    [InlineData("   ", false)]
    [InlineData("kısa", false)]
    [InlineData("has space 0123456789", false)]
    [InlineData("0123456789abcdef01234567", true)]
    [InlineData(" 0123456789abcdef01234567 ", true)]
    public void ExchangeRateApiKeyValidationNeverEchoesTheKey(string? key, bool valid)
    {
        var error = ExchangeRateApiKey.Validate(key);
        Assert.Equal(valid, error == null);
        if (error != null && !string.IsNullOrWhiteSpace(key)) Assert.DoesNotContain(key.Trim(), error);
        if (valid) Assert.Equal("4567", ExchangeRateApiKey.Ending(ExchangeRateApiKey.Normalize(key)));
    }

    [Fact]
    public async Task FetchUsesTheGivenKeyAndMapsProviderErrorsWithoutTheKey()
    {
        using var handler = new Provider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new RatesCache(new Clients(handler), memory);

        var ok = await cache.FetchAsync("platform-key-0001", TimeSpan.FromSeconds(5));
        Assert.True(ok.Ok);
        Assert.Equal(0.025m, ok.Rates.Usd);
        Assert.Equal("https://v6.exchangerate-api.com/v6/platform-key-0001/latest/USD", Assert.Single(handler.Urls));

        foreach (var (mode, expected) in new[] { ("invalid-key", "invalid-key"), ("quota-reached", "quota-reached"),
                     ("free-text", "error"), ("unavailable", "unavailable"), ("malformed", "malformed") })
        {
            handler.Mode = mode;
            var failed = await cache.FetchAsync("platform-key-0001", TimeSpan.FromSeconds(5));
            Assert.False(failed.Ok);
            Assert.Equal(Rates.Empty, failed.Rates);
            Assert.Equal(expected, failed.ErrorType);
        }
    }

    [Fact]
    public async Task HotelsEncryptedKeyMakesGuestRatesUseStoredRatesAndIgnoreTheOldPlainKey()
    {
        using var handler = new Provider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new RatesCache(new Clients(handler), memory);
        var settings = new Dictionary<string, string?>
        {
            [RatesCache.EnabledKey] = "true", ["exchange_rate_api_key"] = "old-hotel-key-0001",
            ["exchange_rate_usd"] = "0.030000", ["exchange_rate_eur"] = "0.026000", ["exchange_rate_sar"] = "0.110000",
            ["exchange_rate_updated_at"] = "2026-11-16T10:00:00.0000000+00:00",
        };

        var rates = await cache.GetAsync(Guid.NewGuid(), settings, default, managedKeyActive: true);
        Assert.Equal(new Rates(0.03m, 0.11m, 0.026m, "2026-11-16T10:00:00.0000000+00:00"), rates);
        Assert.Empty(handler.Urls); // misafir isteği sağlayıcıya gitmez

        // Şifreli anahtar yokken eski düz metin otel anahtarı 16.11 öncesindeki gibi çalışır (geçiş dönemi).
        Assert.Equal(0.025m, (await cache.GetAsync(Guid.NewGuid(), settings)).Usd);
        Assert.Equal("https://v6.exchangerate-api.com/v6/old-hotel-key-0001/latest/USD", Assert.Single(handler.Urls));
    }

    // ---------- sahte sağlayıcı ----------

    internal sealed class Clients(Provider handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) { Assert.Equal(RatesCache.ClientName, name); return new HttpClient(handler, false); }
    }

    internal sealed class Provider : HttpMessageHandler
    {
        public string Mode = "success";
        public List<string> Urls { get; } = [];
        /// <summary>Anahtara göre farklı kur (adreste geçen anahtar → 1 USD kaç TRY); yoksa 40.</summary>
        public Dictionary<string, int> TryByKey { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Urls) Urls.Add(request.RequestUri!.ToString());
            var (status, json) = Mode switch
            {
                "invalid-key" => (HttpStatusCode.Forbidden, "{\"result\":\"error\",\"error-type\":\"invalid-key\"}"),
                "quota-reached" => (HttpStatusCode.TooManyRequests, "{\"result\":\"error\",\"error-type\":\"quota-reached\"}"),
                "free-text" => (HttpStatusCode.OK, "{\"result\":\"error\",\"error-type\":\"something <script>\"}"),
                "unavailable" => (HttpStatusCode.ServiceUnavailable, "<html>down</html>"),
                "malformed" => (HttpStatusCode.OK, "{"),
                _ => (HttpStatusCode.OK, "{\"result\":\"success\",\"conversion_rates\":{\"TRY\":" + Try(request.RequestUri!.ToString()) + ",\"SAR\":3.75,\"EUR\":0.9}}")
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json) });
        }

        private int Try(string url) => TryByKey.FirstOrDefault(p => url.Contains("/" + p.Key + "/")) is { Key: not null } hit ? hit.Value : 40;
    }
}
