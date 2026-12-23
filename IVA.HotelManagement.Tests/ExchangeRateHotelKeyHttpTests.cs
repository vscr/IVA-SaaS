extern alias WebHost;

using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using RatesCache = WebHost::IVA.HotelManagement.Web.Services.GuestExchangeRateCache;
using RefreshWorker = WebHost::IVA.HotelManagement.Web.Services.ExchangeRateRefreshWorker;

namespace IVA.HotelManagement.Tests;

// Otel bazlı ExchangeRate-API anahtarı uçtan uca (docs/EXCHANGE_RATES_PLATFORM.md): gerçek MVC/çerez/antiforgery, yeni ve atılacak
// PostgreSQL veritabanı, sağlayıcı sahte (dış HTTP yok). Anahtar platform otel detayındaki "Döviz kurları" kartında girilir
// (Google Vision kartıyla aynı kalıp); ayrı Platform ayarları sayfası yok. Saatlik iş her oteli kendi anahtarıyla yeniler.
public sealed class ExchangeRateHotelKeyHttpTests
{
    private const string Key = "0123456789abcdef0123abcd";
    private const string KeyB = "fedcba9876543210fedc5678";
    private sealed record Hotel(Guid Id, string Host, string Email);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformOtelDetayindaAnahtariGirerTestEderKaldirirOtelYalnizDurumuGorur()
    {
        using var handler = new PanelCleanupTests.Provider();
        await using var host = await StartAsync(handler);
        var hotel = await HotelAsync(host, "fx-card");
        var detail = $"/Platform/{hotel.Id}";
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        // Otelde eski panelden kalmış düz metin anahtar ve elle girilmiş eski kurlar.
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            await settings.SetValueAsync(ExchangeRateApiKey.LegacyTenantSettingKey, "old-hotel-key-0001");
            await settings.SetValueAsync("exchange_rate_usd", "0.030000");
        }

        // Ayrı Platform ayarları sayfası yok: menüde bağlantı yok, adresler 404.
        var page = await Page(platform, detail);
        Assert.DoesNotContain("/Platform/Settings", page);
        Assert.DoesNotContain("Platform ayarları", page);
        using (var gone = await platform.GetAsync("/Platform/Settings"))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        foreach (var path in new[] { "/Platform/Settings/ExchangeRate", "/Platform/Settings/ExchangeRate/Test", "/Platform/Settings/ExchangeRate/Remove" })
            using (var gone = await IsolatedSaasHost.PostAsync(platform, detail, path, new() { ["apiKey"] = Key }))
                Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        // Başlangıç: anahtar yok; eski anahtar uyarısı ve saklanan kur görünür (anahtarın değeri değil).
        var card = Card(page);
        Assert.Contains($"action=\"/Platform/{hotel.Id}/ExchangeRate\"", card);
        Assert.Contains("id=\"exchangeRateApiKey\" type=\"password\" name=\"apiKey\"", card);
        Assert.Contains("id=\"exchangeRateTest\"", card);
        Assert.Contains("Eksik", card);
        Assert.Contains("id=\"exchangeRateLegacy\"", card);
        Assert.Contains("1 ₺ = <b>0.0300</b> USD", card);
        Assert.DoesNotContain("old-hotel-key-0001", page);
        Assert.DoesNotContain("id=\"exchangeRateRemove\"", page);
        Assert.Contains("href=\"#doviz\"", page);
        var payment = await Page(owner, "/Admin/PaymentMethods");
        Assert.Contains("Kurlar güncellenmiyor", payment);
        Assert.DoesNotContain("old-hotel-key-0001", payment);

        // Antiforgery'siz istek ve geçersiz biçim kaydedilmez.
        using (var noToken = await platform.PostAsync(detail + "/ExchangeRate", Form(("apiKey", Key))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var noToken = await platform.PostAsync(detail + "/ExchangeRate/Test", Form(("apiKey", Key))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var noToken = await platform.PostAsync(detail + "/ExchangeRate/Remove", Form()))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var invalid = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/ExchangeRate", new() { ["apiKey"] = "kısa anahtar" }))
        {
            Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
            var body = await invalid.Content.ReadAsStringAsync();
            Assert.Contains(ToastNotificationTests.Toasts(body), t => t.Type == "error" && t.Text.StartsWith("Bu bir ExchangeRate-API anahtarına benzemiyor."));
            Assert.DoesNotContain("kısa anahtar", Decode(body));
        }
        Assert.Null(await PayloadAsync(host, hotel));
        Assert.Empty(handler.Urls);

        // Otel sahibi platform uç noktalarına ulaşamaz (otel adresinde /Platform yok); oturumsuz platform isteği reddedilir.
        foreach (var path in new[] { "/ExchangeRate", "/ExchangeRate/Remove", "/ExchangeRate/Test" })
        {
            using var refused = await owner.PostAsync(detail + path,
                Form(("apiKey", Key), ("__RequestVerificationToken", IsolatedSaasHost.Input(payment, "__RequestVerificationToken"))));
            Assert.False(refused.IsSuccessStatusCode);
            Assert.DoesNotContain("#doviz", refused.Headers.Location?.OriginalString ?? "");
        }
        using (var anonymous = host.Client(IsolatedSaasHost.PlatformHost))
        {
            using var denied = await anonymous.PostAsync(detail + "/ExchangeRate", Form(("apiKey", Key)));
            Assert.False(denied.IsSuccessStatusCode);
        }
        Assert.Null(await PayloadAsync(host, hotel));
        Assert.Empty(handler.Urls);

        // Test: yazılan anahtar (kaydedilmez); sonuç Türkçe, anahtarı içermez.
        var tested = await TestAsync(platform, detail, Key);
        Assert.True(tested.GetProperty("ok").GetBoolean());
        Assert.Equal("Bağlantı başarılı: 1 ₺ = 0.0250 USD.", tested.GetProperty("message").GetString());
        Assert.DoesNotContain(Key, tested.GetRawText());
        Assert.Null(await PayloadAsync(host, hotel));
        var empty = await TestAsync(platform, detail, "");
        Assert.False(empty.GetProperty("ok").GetBoolean());
        Assert.Equal("Test için API anahtarını yazın ya da önce kaydedin.", empty.GetProperty("message").GetString());

        // Kaydet: kurlar hemen bir kez yenilenir; sayfada yalnız son 4 karakter; veritabanında şifreli; eski düz metin anahtar silinir.
        handler.Urls.Clear();
        using (var saved = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/ExchangeRate", new() { ["apiKey"] = " " + Key + " " }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.EndsWith("#doviz", saved.Headers.Location!.OriginalString);
        }
        Assert.Equal($"https://v6.exchangerate-api.com/v6/{Key}/latest/USD", Assert.Single(handler.Urls));
        page = await Page(platform, detail);
        Assert.Contains(ToastNotificationTests.Toasts(page), t => t.Type == "success" && t.Text == "Döviz kuru API anahtarı kaydedildi. Kurlar güncellendi: 1 ₺ = 0.0250 USD.");
        card = Card(page);
        Assert.Contains("Kayıtlı anahtar: <span class=\"mono\">••••abcd</span>", card);
        Assert.Contains("kaydedildi", card);
        Assert.Contains("<summary class=\"btn btn-sm\">Değiştir</summary>", card);
        Assert.Contains("Hazır", card);
        Assert.Contains("1 ₺ = <b>0.0250</b> USD · <b>0.0225</b> EUR · <b>0.0938</b> SAR · son güncelleme ", card);
        Assert.DoesNotContain("id=\"exchangeRateLegacy\"", card);
        Assert.Contains("id=\"exchangeRateRemove\"", page);
        Assert.DoesNotContain(Key, page);
        var payload = await PayloadAsync(host, hotel);
        Assert.NotNull(payload);
        Assert.DoesNotContain(Key, payload);
        await using (var scope = await TenantScopeAsync(host, hotel))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            Assert.Null(await settings.GetValueAsync(ExchangeRateApiKey.LegacyTenantSettingKey));
            Assert.Equal("0.025000", await settings.GetValueAsync("exchange_rate_usd"));
            Assert.False(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings.AsNoTracking()
                .AnyAsync(s => s.Value != null && s.Value.Contains(Key)));
        }

        // Otel paneli: kurlar otomatik; anahtar hiçbir sayfada yok. Misafir kur ucu sağlayıcıya gitmez, saklanan kuru döner.
        payment = await Page(owner, "/Admin/PaymentMethods");
        Assert.Contains("Kurlar otomatik", payment);
        Assert.Contains("1 ₺ = 0.0250 USD", payment);
        Assert.DoesNotContain(Key, payment);
        using (var display = await IsolatedSaasHost.PostAsync(owner, "/Admin/PaymentMethods", "/Admin/PaymentMethods/UpdateExchangeDisplay",
                   new() { ["enabled"] = "true", ["returnTab"] = "odeme" }))
            Assert.Equal(HttpStatusCode.Redirect, display.StatusCode);
        handler.Urls.Clear();
        using var guest = host.Client(hotel.Host);
        using (var rates = await guest.GetAsync("/Admin/ExchangeRate/Rates"))
        {
            Assert.Equal(HttpStatusCode.OK, rates.StatusCode);
            var json = JsonSerializer.Deserialize<JsonElement>(await rates.Content.ReadAsStringAsync());
            Assert.Equal(0.025m, json.GetProperty("usd").GetDecimal());
            Assert.DoesNotContain(Key, json.GetRawText());
        }
        Assert.Empty(handler.Urls);

        // Kayıtlı anahtarla test; sağlayıcı hatası Türkçe ileti olur.
        handler.Mode = "invalid-key";
        var bad = await TestAsync(platform, detail, "");
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.StartsWith("Anahtar geçersiz", bad.GetProperty("message").GetString());
        Assert.Equal($"https://v6.exchangerate-api.com/v6/{Key}/latest/USD", Assert.Single(handler.Urls));
        handler.Mode = "success";

        // Değiştir: başarısız kur alımında anahtar yine kaydedilir, kurlar korunur.
        handler.Mode = "quota-reached";
        using (var changed = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/ExchangeRate", new() { ["apiKey"] = KeyB }))
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        handler.Mode = "success";
        page = await Page(platform, detail);
        Assert.Contains("••••5678", Card(page));
        Assert.Contains(ToastNotificationTests.Toasts(page), t => t.Text.StartsWith("Döviz kuru API anahtarı kaydedildi, ancak kurlar şimdi alınamadı: ExchangeRate-API aylık istek kotası doldu."));
        Assert.Contains("1 ₺ = <b>0.0250</b> USD", Card(page));

        // Kaldır: kart eksik, otel son kurla devam eder; misafir ucu saklanan kuru döner (eski anahtar artık yok).
        using (var removed = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/ExchangeRate/Remove", new()))
        {
            Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
            Assert.EndsWith("#doviz", removed.Headers.Location!.OriginalString);
        }
        Assert.Null(await PayloadAsync(host, hotel));
        page = await Page(platform, detail);
        Assert.DoesNotContain("id=\"exchangeRateRemove\"", page);
        Assert.Contains("Eksik", Card(page));
        Assert.Contains("1 ₺ = <b>0.0250</b> USD", Card(page));
        Assert.Contains("Kurlar güncellenmiyor", await Page(owner, "/Admin/PaymentMethods"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SaatlikIsHerOteliKendiAnahtariylaYenilerAnahtarsizOteliAtlar()
    {
        using var handler = new PanelCleanupTests.Provider();
        handler.TryByKey[Key] = 40;
        handler.TryByKey[KeyB] = 50;
        await using var host = await StartAsync(handler);
        var a = await HotelAsync(host, "fx-worker-a");
        var b = await HotelAsync(host, "fx-worker-b");
        var c = await HotelAsync(host, "fx-worker-c");
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        foreach (var (hotel, key) in new[] { (a, Key), (b, KeyB) })
            using (var saved = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{hotel.Id}", $"/Platform/{hotel.Id}/ExchangeRate", new() { ["apiKey"] = key }))
                Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        // C'nin anahtarı yok; elle girilmiş eski kurları ve eski düz metin anahtarı var. A'nın şifreli kaydı C'ye kopyalansa da çözülmez.
        await using (var scope = await TenantScopeAsync(host, c))
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            await settings.SetValueAsync("exchange_rate_usd", "0.030000");
            await settings.SetValueAsync("exchange_rate_updated_at", "2026-01-01T00:00:00.0000000+00:00");
            await settings.SetValueAsync(ExchangeRateApiKey.LegacyTenantSettingKey, "old-hotel-key-0003");
        }
        var copied = await PayloadAsync(host, a);
        await using (var scope = await TenantScopeAsync(host, c))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = TenantExchangeRateKeyStore.Section, ProtectedPayload = copied! });
            await db.SaveChangesAsync();
            Assert.Null(await scope.ServiceProvider.GetRequiredService<ITenantExchangeRateKey>().GetApiKeyAsync());
        }

        // Kayıttan hemen sonra tur: kurlar taze, sağlayıcıya gidilmez (otel başına saatte en çok bir çağrı).
        handler.Urls.Clear();
        var now = DateTimeOffset.UtcNow;
        var summary = await Worker(host, now).RunOnceAsync(default);
        Assert.Empty(handler.Urls);
        Assert.Equal((0, 2), (summary.Refreshed, summary.Fresh));

        // Bir saat sonra: A ve B kendi anahtarıyla birer çağrı; C atlanır (eski düz metin anahtar kullanılmaz), kurları kalır.
        summary = await Worker(host, now.AddHours(1)).RunOnceAsync(default);
        Assert.Equal((2, 0, 0, 2), (summary.Refreshed, summary.Fresh, summary.Failed, summary.ProviderCalls));
        Assert.True(summary.Skipped >= 1);
        Assert.Equal(
            new[] { $"https://v6.exchangerate-api.com/v6/{Key}/latest/USD", $"https://v6.exchangerate-api.com/v6/{KeyB}/latest/USD" }.Order(),
            handler.Urls.Order());
        Assert.Equal("0.025000", await SettingAsync(host, a, "exchange_rate_usd"));
        Assert.Equal("0.020000", await SettingAsync(host, b, "exchange_rate_usd"));
        Assert.Equal("0.030000", await SettingAsync(host, c, "exchange_rate_usd"));
        Assert.Equal("2026-01-01T00:00:00.0000000+00:00", await SettingAsync(host, c, "exchange_rate_updated_at"));

        // Sağlayıcı hatası: kurlar yazılmaz, otellerin son kurları korunur.
        handler.Urls.Clear();
        handler.Mode = "unavailable";
        summary = await Worker(host, now.AddHours(3)).RunOnceAsync(default);
        Assert.Equal((0, 2), (summary.Refreshed, summary.Failed));
        Assert.Equal("0.025000", await SettingAsync(host, a, "exchange_rate_usd"));
        handler.Mode = "success";

        // Aynı anahtar iki otelde kayıtlıysa turda bir kez sorulur.
        using (var same = await IsolatedSaasHost.PostAsync(platform, $"/Platform/{b.Id}", $"/Platform/{b.Id}/ExchangeRate", new() { ["apiKey"] = Key }))
            Assert.Equal(HttpStatusCode.Redirect, same.StatusCode);
        handler.Urls.Clear();
        summary = await Worker(host, now.AddHours(5)).RunOnceAsync(default);
        Assert.Equal((2, 1), (summary.Refreshed, summary.ProviderCalls));
        Assert.Equal("0.025000", await SettingAsync(host, b, "exchange_rate_usd"));
    }

    // ---------- yardımcılar ----------

    private static Task<IsolatedSaasHost> StartAsync(PanelCleanupTests.Provider handler) =>
        IsolatedSaasHost.StartAsync(configureServices: s =>
        {
            s.RemoveAll<RatesCache>();
            s.AddSingleton(sp => new RatesCache(new PanelCleanupTests.Clients(handler), sp.GetRequiredService<IMemoryCache>()));
        });

    private static RefreshWorker Worker(IsolatedSaasHost host, DateTimeOffset now) =>
        new(host.Services.GetRequiredService<TenantJobDispatcher>(), host.Services.GetRequiredService<RatesCache>(),
            NullLogger<RefreshWorker>.Instance, new FixedClock(now));

    private static string Decode(string html) => WebUtility.HtmlDecode(html);

    private static async Task<string> Page(HttpClient client, string path) => Decode(await IsolatedSaasHost.PageAsync(client, path));

    private static string Card(string html)
    {
        var start = html.IndexOf("<section class=\"card section\" id=\"doviz\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "Döviz kurları kartı yok.");
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private static async Task<JsonElement> TestAsync(HttpClient platform, string detail, string apiKey)
    {
        using var response = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/ExchangeRate/Test", new() { ["apiKey"] = apiKey });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string?> PayloadAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantIntegrationCredentials.AsNoTracking()
            .Where(c => c.Section == TenantExchangeRateKeyStore.Section).Select(c => c.ProtectedPayload).SingleOrDefaultAsync();
    }

    private static async Task<string?> SettingAsync(IsolatedSaasHost host, Hotel hotel, string key)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        return await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetValueAsync(key);
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        return new(result.Tenant.Id, domain.Host, slug + "@example.test");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
