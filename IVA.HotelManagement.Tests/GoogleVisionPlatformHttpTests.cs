using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Otel bazlı Google Vision anahtarı uçtan uca (docs/PASSPORT_OCR_VISION.md): gerçek MVC/çerez/antiforgery, yeni ve atılacak
// PostgreSQL veritabanı. Google'a gidilmez: Vision API sahte. Platform kartı yalnız son 4 karakteri gösterir; kaydet/kaldır/test
// yalnız platformda; otel anahtarı hiç görmez; KBS okuma alanları anahtar + modül varken görünür, ikisinden biri yoksa gizli.
public sealed class GoogleVisionPlatformHttpTests
{
    private const string Key = "AIzaSyD-synthetic-vision-key-0001234";
    private const string NewKey = "AIzaSyD-synthetic-vision-key-0005678";
    private const string BadKey = "AIzaSyD-bad-synthetic-vision-key-0000";
    private sealed record Hotel(Guid Id, string Host, string Email);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformAnahtariGirerTestEderKaldirirOtelYalnizDurumuGorur()
    {
        var api = new FakeVisionApi();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s =>
        {
            s.RemoveAll<IGoogleVisionApi>();
            s.AddSingleton<IGoogleVisionApi>(api);
        });
        var hotel = await HotelAsync(host, "vision-key");
        var reservation = await ReservationAsync(host, hotel);
        var detail = $"/Platform/{hotel.Id}";
        var daily = $"/Admin/ReservationManagement/KbsDaily?add={reservation}";
        const string integrations = "/Admin/Integrations";
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        // Başlangıç: anahtar yok, modül kapalı; yalnız anahtar alanı, test ve kaydet.
        var page = await Page(platform, detail);
        var card = Card(page);
        Assert.Contains($"action=\"/Platform/{hotel.Id}/Vision\"", card);
        Assert.Contains("id=\"visionApiKey\" type=\"password\" name=\"apiKey\"", card);
        Assert.Contains("id=\"visionTest\"", card);
        Assert.Contains("Modül “Pasaport/kimlik okuma”: <b>kapalı</b>", card);
        Assert.Contains("Okuma için hem anahtar hem modül gerekir.", card);
        Assert.Contains("Eksik", card);
        Assert.DoesNotContain("id=\"visionRemove\"", page);
        Assert.Contains("href=\"#vision\"", page);
        Assert.DoesNotContain("id=\"kbsPpFiles\"", await Page(owner, daily));

        // Modül açık ama anahtar ve platform hesabı yok: okuma alanları gizli, uç nokta Vision'a gitmeden reddeder.
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic OCR", [ModuleKeys.PassportOcr]);
        Assert.Contains("Modül “Pasaport/kimlik okuma”: <b>açık</b>", Card(await Page(platform, detail)));
        var dailyPage = await Page(owner, daily);
        Assert.DoesNotContain("id=\"kbsPpFiles\"", dailyPage);
        Assert.Equal("Pasaport okuma bu otel için açık değil.", (await OcrAsync(owner, dailyPage)).GetProperty("error").GetString());
        Assert.Contains("Platform yöneticisi ayarlamadı", await Page(owner, integrations));
        Assert.Empty(api.Read);

        // Antiforgery'siz istek ve geçersiz biçim kaydedilmez.
        using (var noToken = await platform.PostAsync(detail + "/Vision", Form(("apiKey", Key))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var invalid = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Vision", new() { ["apiKey"] = "kısa anahtar" }))
        {
            Assert.Equal(HttpStatusCode.OK, invalid.StatusCode);
            var body = await invalid.Content.ReadAsStringAsync();
            Assert.Contains(ToastNotificationTests.Toasts(body), t => t.Type == "error" && t.Text.StartsWith("Bu bir Google API anahtarına benzemiyor."));
            Assert.DoesNotContain("kısa anahtar", Decode(body));
        }
        Assert.Null(await PayloadAsync(host, hotel));

        // Kaydet: sayfada yalnız son 4 karakter ve tarih; veritabanında şifreli.
        using (var saved = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Vision", new() { ["apiKey"] = " " + Key + " " }))
        {
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            Assert.EndsWith("#vision", saved.Headers.Location!.OriginalString);
        }
        page = await Page(platform, detail);
        card = Card(page);
        Assert.Contains("Kayıtlı anahtar: <span class=\"mono\">••••1234</span>", card);
        Assert.Contains("kaydedildi · Bu ay 0 okuma", card);
        Assert.Contains("<summary class=\"btn btn-sm\">Değiştir</summary>", card);
        Assert.Contains("id=\"visionRemove\"", page);
        Assert.Contains("Hazır", card);
        Assert.DoesNotContain(Key, page);
        Assert.DoesNotContain("value=\"AIza", page);
        var payload = await PayloadAsync(host, hotel);
        Assert.NotNull(payload);
        Assert.DoesNotContain(Key, payload);

        // Otel paneli: okuma alanları açık, durum "Hazır"; anahtar hiçbir sayfada yok.
        dailyPage = await Page(owner, daily);
        Assert.Contains("id=\"kbsPpFiles\"", dailyPage);
        Assert.Contains("kbs-tc-file", dailyPage);
        Assert.DoesNotContain(Key, dailyPage);
        var ownerIntegrations = await Page(owner, integrations);
        Assert.Contains("id=\"ocrReadyState\">Hazır<", ownerIntegrations);
        Assert.DoesNotContain(Key, ownerIntegrations);

        // Okuma otelin anahtarıyla gider ve bu ayın sayacına yazılır.
        var read = await OcrAsync(owner, dailyPage);
        Assert.True(read.GetProperty("success").GetBoolean());
        Assert.Equal("Smith", read.GetProperty("lastName").GetString());
        Assert.Equal([Key], api.Read);
        Assert.Contains("Bu ay 1 okuma", Card(await Page(platform, detail)));

        // Otel sahibi platform uç noktalarına ulaşamaz (otel adresinde yok); oturumsuz platform isteği reddedilir. Anahtar değişmez.
        foreach (var path in new[] { "/Vision", "/Vision/Remove", "/Vision/Test" })
        {
            using var refused = await owner.PostAsync(detail + path,
                Form(("apiKey", NewKey), ("__RequestVerificationToken", IsolatedSaasHost.Input(dailyPage, "__RequestVerificationToken"))));
            Assert.False(refused.IsSuccessStatusCode);
            Assert.DoesNotContain("#vision", refused.Headers.Location?.OriginalString ?? "");
        }
        using (var anonymous = host.Client(IsolatedSaasHost.PlatformHost))
        using (var denied = await anonymous.PostAsync(detail + "/Vision/Remove", Form()))
            Assert.False(denied.IsSuccessStatusCode);
        Assert.Equal(payload, await PayloadAsync(host, hotel));
        Assert.Empty(api.Checked);

        // Test: yazılan anahtar (kaydedilmez) ya da boşsa kayıtlı anahtar; sonuç Türkçe, anahtarı içermez.
        using (var noToken = await platform.PostAsync(detail + "/Vision/Test", Form(("apiKey", BadKey))))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        var bad = await TestAsync(platform, detail, BadKey);
        Assert.False(bad.GetProperty("ok").GetBoolean());
        Assert.StartsWith("Anahtar geçersiz", bad.GetProperty("message").GetString());
        Assert.DoesNotContain(BadKey, bad.GetRawText());
        var good = await TestAsync(platform, detail, "");
        Assert.True(good.GetProperty("ok").GetBoolean());
        Assert.Equal("Bağlantı başarılı: Google Vision bu anahtarla çalışıyor.", good.GetProperty("message").GetString());
        Assert.Equal([BadKey, Key], api.Checked);
        Assert.Equal(payload, await PayloadAsync(host, hotel)); // test kaydetmez

        // Değiştir: yeni anahtar okumada hemen kullanılır (önbellek yok).
        using (var changed = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Vision", new() { ["apiKey"] = NewKey }))
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        Assert.Contains("••••5678", Card(await Page(platform, detail)));
        await OcrAsync(owner, await Page(owner, daily));
        Assert.Equal([Key, NewKey], api.Read);

        // Kaldır: okuma alanları gizlenir, otel "ayarlanmadı" görür.
        using (var removed = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Vision/Remove", new()))
        {
            Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
            Assert.EndsWith("#vision", removed.Headers.Location!.OriginalString);
        }
        Assert.Null(await PayloadAsync(host, hotel));
        page = await Page(platform, detail);
        Assert.DoesNotContain("id=\"visionRemove\"", page);
        Assert.Contains("Bu ay 2 okuma", Card(page));
        Assert.DoesNotContain("id=\"kbsPpFiles\"", await Page(owner, daily));
        Assert.Contains("Platform yöneticisi ayarlamadı", await Page(owner, integrations));

        // Sayaç otel panelinin ayar servisinden yazılamaz.
        await using (var scope = await TenantScopeAsync(host, hotel))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.ServiceProvider.GetRequiredService<ISiteSettingService>()
                .SetValueAsync(VisionApiKey.UsageKey(DateTime.UtcNow), "0"));
    }

    // ---------- yardımcılar ----------

    private static string Decode(string html) => WebUtility.HtmlDecode(html);

    private static async Task<string> Page(HttpClient client, string path) => Decode(await IsolatedSaasHost.PageAsync(client, path));

    private static string Card(string html)
    {
        var start = html.IndexOf("<section class=\"card section\" id=\"vision\">", StringComparison.Ordinal);
        Assert.True(start >= 0, "Vision kartı yok.");
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private static async Task<JsonElement> TestAsync(HttpClient platform, string detail, string apiKey)
    {
        using var response = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/Vision/Test", new() { ["apiKey"] = apiKey });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> OcrAsync(HttpClient owner, string pageHtml)
    {
        using var form = new MultipartFormDataContent
        {
            { new StringContent(IsolatedSaasHost.Input(pageHtml, "__RequestVerificationToken")), "__RequestVerificationToken" }
        };
        var file = new ByteArrayContent([1, 0, 0, 0]);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(file, "file", "pasaport.jpg");
        using var response = await owner.PostAsync("/Admin/ReservationManagement/Guest/OcrPassport", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string?> PayloadAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantIntegrationCredentials.AsNoTracking()
            .Where(c => c.Section == TenantVisionKeyStore.Section).Select(c => c.ProtectedPayload).SingleOrDefaultAsync();
    }

    private static async Task<AsyncServiceScope> TenantScopeAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope;
    }

    private static async Task<int> ReservationAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await TenantScopeAsync(host, hotel);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = new Room { Name = "Synthetic 101", RoomCode = "101", IsActive = true, Capacity = 4, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        var day = DateTime.SpecifyKind(DateTime.Today, DateTimeKind.Unspecified);
        var reservation = new Reservation
        {
            RoomId = room.Id, GuestName = "Synthetic 101", GuestCount = 2, TotalPrice = 1000, Currency = "TL",
            CheckInDate = day, CheckOutDate = day.AddDays(2), Status = ReservationStatus.CheckedIn
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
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

    // Sahte Vision: okunan anahtarları ve test edilen anahtarları kaydeder; "bad" içeren anahtar geçersizdir.
    private sealed class FakeVisionApi : IGoogleVisionApi
    {
        public List<string> Read { get; } = [];
        public List<string> Checked { get; } = [];

        public Task<string?> DetectTextAsync(string apiKey, byte[] content, bool isPdf, CancellationToken cancellationToken = default)
        {
            lock (Read) Read.Add(apiKey);
            return Task.FromResult<string?>("PASAPORT\nP<GBRSMITH<<JOHN<PAUL<<<<<<<<<<<<<<<<<<<<<<<\n1234567897GBR8501014M3001012<<<<<<<<<<<<<<08");
        }

        public Task<VisionKeyCheck> CheckKeyAsync(string apiKey, CancellationToken cancellationToken = default)
        {
            lock (Checked) Checked.Add(apiKey);
            return Task.FromResult(VisionErrorMapper.Check(apiKey.Contains("bad") ? VisionErrorKind.InvalidKey : VisionErrorKind.None, 200));
        }
    }
}
