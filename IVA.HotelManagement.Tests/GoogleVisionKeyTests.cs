using System.Net;
using System.Text;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Application.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Otel bazlı Google Vision anahtarı (docs/PASSPORT_OCR_VISION.md): maskeleme, otel ayrımı, anahtar/platform hesabı sırası,
// Google hata eşlemesi. Gerçek Google'a gidilmez: REST istemcisi sahte HTTP işleyiciyle, okuma servisi sahte API ile sınanır.
public sealed class GoogleVisionKeyTests
{
    private const string KeyA = "AIzaSyA-synthetic-test-key-aaaa1234";
    private const string KeyB = "AIzaSyB-synthetic-test-key-bbbb5678";

    [Fact]
    public void Anahtar_yalniz_son_dort_karakterle_gosterilir_ve_bicim_denetlenir()
    {
        Assert.Equal("1234", VisionApiKey.Ending(KeyA));
        Assert.Equal("••••1234", VisionApiKey.Masked(KeyA));
        Assert.Null(VisionApiKey.Ending("abc"));
        Assert.Equal("••••", VisionApiKey.Masked(null));

        Assert.Null(VisionApiKey.Validate("  " + KeyA + " "));
        Assert.Equal("API anahtarını girin.", VisionApiKey.Validate("   "));
        Assert.NotNull(VisionApiKey.Validate("kısa"));
        Assert.NotNull(VisionApiKey.Validate("AIzaSy boşluklu anahtar 1234567890"));
        Assert.NotNull(VisionApiKey.Validate(new string('a', VisionApiKey.MaxLength + 1)));

        Assert.Equal("ocr_usage_202611", VisionApiKey.UsageKey(new DateTime(2026, 11, 16, 0, 0, 0, DateTimeKind.Utc)));
        Assert.True(VisionApiKey.IsUsageKey("OCR_USAGE_202611"));
        Assert.False(VisionApiKey.IsUsageKey("site_name"));
    }

    [Fact]
    public async Task Anahtar_otel_bazli_sifrelenir_baska_otel_okuyamaz_ve_kopya_cozulmez()
    {
        var (options, a, b) = await TwoTenantsAsync();
        var protection = new EphemeralDataProtectionProvider();
        await using var dbA = new ApplicationDbContext(options, new TestTenant(a));
        await using var dbB = new ApplicationDbContext(options, new TestTenant(b));
        var storeA = new TenantVisionKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection));
        var storeB = new TenantVisionKeyStore(dbB, new TenantSensitiveDataProtector(dbB, protection));

        await storeA.SaveAsync(" " + KeyA + " ");
        Assert.Equal(KeyA, await storeA.GetApiKeyAsync());
        var info = await storeA.GetInfoAsync();
        Assert.Equal((true, false, "1234"), (info.Saved, info.Unreadable, info.Ending));
        Assert.NotNull(info.SavedAtUtc);
        var row = await dbA.TenantIntegrationCredentials.AsNoTracking().SingleAsync(c => c.Section == TenantVisionKeyStore.Section);
        Assert.DoesNotContain(KeyA, row.ProtectedPayload);
        Assert.StartsWith(TenantSensitiveDataProtector.Prefix, row.ProtectedPayload);

        // B'nin kaydı yok: A'nın anahtarı görünmez.
        Assert.Null(await storeB.GetApiKeyAsync());
        Assert.False((await storeB.GetInfoAsync()).Saved);

        // A'nın şifreli değeri B'ye kopyalansa da çözülmez (amaç anahtarında otel kimliği var).
        dbB.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = TenantVisionKeyStore.Section, ProtectedPayload = row.ProtectedPayload });
        await dbB.SaveChangesAsync();
        Assert.Null(await storeB.GetApiKeyAsync());
        Assert.True((await storeB.GetInfoAsync()).Unreadable);

        // Değiştir ve kaldır.
        await storeA.SaveAsync(KeyB);
        Assert.Equal(KeyB, await storeA.GetApiKeyAsync());
        Assert.Equal(1, await dbA.TenantIntegrationCredentials.CountAsync(c => c.Section == TenantVisionKeyStore.Section));
        Assert.True(await storeA.RemoveAsync());
        Assert.False(await storeA.RemoveAsync());
        Assert.Null(await storeA.GetApiKeyAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => storeA.SaveAsync("geçersiz anahtar"));
    }

    [Fact]
    public async Task Okuma_sirasi_once_otelin_anahtari_sonra_platform_hesabi_yoksa_kapali()
    {
        var (options, a, b) = await TwoTenantsAsync();
        var protection = new EphemeralDataProtectionProvider();
        var api = new FakeApi();
        var now = new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc);
        var withPlatform = new PlatformVisionClient(Config(("GoogleVision:CredentialsJson", "{\"type\":\"service_account\"}")), NullLogger<PlatformVisionClient>.Instance);
        var noPlatform = new PlatformVisionClient(Config(), NullLogger<PlatformVisionClient>.Instance);
        Assert.True(withPlatform.IsConfigured);
        Assert.False(noPlatform.IsConfigured);
        Assert.False(new PlatformVisionClient(Config(("GoogleVision:CredentialsPath", "/nope/key.json")), NullLogger<PlatformVisionClient>.Instance).IsConfigured);

        PassportOcrService Ocr(ApplicationDbContext db, PlatformVisionClient platform) => new(platform,
            api, new TenantVisionKeyStore(db, new TenantSensitiveDataProtector(db, protection)), NullLogger<PassportOcrService>.Instance,
            new FixedClock(now));

        await using var dbA = new ApplicationDbContext(options, new TestTenant(a));
        await using var dbB = new ApplicationDbContext(options, new TestTenant(b));

        // Anahtar yok, platform hesabı yok: kapalı, Google'a gidilmez.
        var none = Ocr(dbA, noPlatform);
        Assert.False(await none.IsConfiguredAsync());
        Assert.Equal(PassportOcrService.NotConfiguredMessage, (await none.ExtractAsync([1, 2, 3], "image/jpeg")).Error);
        Assert.False((await none.ExtractTcNumberAsync([1, 2, 3], "image/jpeg")).Ok);
        Assert.Empty(api.Calls);

        // Anahtar yok, platform hesabı var: yedek kullanılabilir (gerçek gRPC çağrısı burada yapılmaz).
        Assert.True(await Ocr(dbA, withPlatform).IsConfiguredAsync());

        // A'nın anahtarı varken platform hesabı da olsa önce otelin anahtarı; B anahtarsız kalır.
        await new TenantVisionKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection)).SaveAsync(KeyA);
        var ocrA = Ocr(dbA, withPlatform);
        Assert.True(await ocrA.IsConfiguredAsync());
        api.Text = "PASAPORT\nP<GBRSMITH<<JOHN<PAUL<<<<<<<<<<<<<<<<<<<<<<<\n1234567897GBR8501014M3001012<<<<<<<<<<<<<<08";
        var read = await ocrA.ExtractAsync([1, 2, 3], "image/jpeg");
        Assert.True(read.Success);
        Assert.Equal("Smith", read.LastName);
        api.Text = "T.C. KİMLİK NO 10000000146";
        Assert.Equal("10000000146", (await Ocr(dbA, withPlatform).ExtractTcNumberAsync(Encoding.ASCII.GetBytes("%PDF-1.4"), "application/pdf")).TcNumber);
        Assert.Equal([(KeyA, false), (KeyA, true)], api.Calls);
        Assert.False(await Ocr(dbB, noPlatform).IsConfiguredAsync());

        // Başarılı çağrılar bu ayın sayacına yazılır; B'ninki ayrı.
        var usageA = new TenantVisionKeyStore(dbA, new TenantSensitiveDataProtector(dbA, protection));
        Assert.Equal(2, await usageA.MonthUsageAsync(now));
        Assert.Equal(0, await usageA.MonthUsageAsync(now.AddMonths(1)));
        Assert.Equal(0, await new TenantVisionKeyStore(dbB, new TenantSensitiveDataProtector(dbB, protection)).MonthUsageAsync(now));
        // Sayaç otel panelinin ayar servisinden yazılamaz.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new SiteSettingService(dbA).SetValueAsync(VisionApiKey.UsageKey(now), "0"));

        // Google hatası: otele genel ileti, anahtar yok; sayaç artmaz.
        api.Fail = VisionErrorKind.BillingDisabled;
        var failed = await Ocr(dbA, withPlatform).ExtractAsync([1, 2, 3], "image/png");
        Assert.False(failed.Success);
        Assert.Equal("Pasaport okunamadı (Google Vision hatası). Sorun sürerse platform yöneticisine bildirin.", failed.Error);
        Assert.DoesNotContain(KeyA, failed.Error);
        Assert.Equal(2, await usageA.MonthUsageAsync(now));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "{\"responses\":[{}]}", VisionErrorKind.None)]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":{\"code\":400,\"message\":\"API key not valid. Please pass a valid API key.\",\"status\":\"INVALID_ARGUMENT\",\"details\":[{\"@type\":\"type.googleapis.com/google.rpc.ErrorInfo\",\"reason\":\"API_KEY_INVALID\",\"domain\":\"googleapis.com\"}]}}", VisionErrorKind.InvalidKey)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"message\":\"Cloud Vision API has not been used in project 123 before or it is disabled.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"SERVICE_DISABLED\"}]}}", VisionErrorKind.ApiDisabled)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"message\":\"This API method requires billing to be enabled.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"BILLING_DISABLED\"}]}}", VisionErrorKind.BillingDisabled)]
    [InlineData(HttpStatusCode.OK, "{\"responses\":[{\"error\":{\"code\":7,\"message\":\"This API method requires billing to be enabled. Please enable billing on project #123.\"}}]}", VisionErrorKind.BillingDisabled)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"message\":\"Requests to this API vision.googleapis.com method google.cloud.vision.v1.ImageAnnotator.BatchAnnotateImages are blocked.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"API_KEY_SERVICE_BLOCKED\"}]}}", VisionErrorKind.KeyRestricted)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"API_KEY_IP_ADDRESS_BLOCKED\"}]}}", VisionErrorKind.KeyRestricted)]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":{\"code\":429,\"status\":\"RESOURCE_EXHAUSTED\"}}", VisionErrorKind.Quota)]
    [InlineData(HttpStatusCode.InternalServerError, "<html>oops</html>", VisionErrorKind.Unknown)]
    public async Task Google_hatalari_Turkce_sonuca_eslenir_anahtar_yalniz_baslikta(HttpStatusCode status, string body, VisionErrorKind expected)
    {
        var handler = new Handler(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        var api = new GoogleVisionRestApi(new HttpClient(handler) { BaseAddress = GoogleVisionRestApi.BaseAddress });

        var result = await api.CheckKeyAsync(KeyA);

        Assert.Equal(expected, result.Kind);
        Assert.Equal(expected == VisionErrorKind.None, result.Ok);
        Assert.Equal(VisionErrorMapper.Check(expected, (int)status).Message, result.Message);
        Assert.DoesNotContain(KeyA, result.Message);
        Assert.DoesNotContain("123", result.Message); // Google'ın proje numarası taşınmaz
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://vision.googleapis.com/v1/images:annotate", request.Url);
        Assert.DoesNotContain(KeyA, request.Url);
        Assert.Equal(KeyA, request.ApiKey);
        Assert.Contains("TEXT_DETECTION", request.Body);
        Assert.Contains(Convert.ToBase64String(GoogleVisionRestApi.TestImage), request.Body);
        Assert.DoesNotContain(KeyA, request.Body);
    }

    [Fact]
    public async Task Ag_hatasi_ve_zaman_asimi_ag_hatasi_olarak_doner_metin_okuma_pdf_ilk_sayfa()
    {
        var down = new GoogleVisionRestApi(new HttpClient(new Handler(_ => throw new HttpRequestException("No such host is known.")))
            { BaseAddress = GoogleVisionRestApi.BaseAddress });
        var network = await down.CheckKeyAsync(KeyA);
        Assert.Equal(VisionErrorKind.Network, network.Kind);
        Assert.StartsWith("Ağ hatası", network.Message);
        var slow = new GoogleVisionRestApi(new HttpClient(new Handler(_ => throw new TaskCanceledException("timeout")))
            { BaseAddress = GoogleVisionRestApi.BaseAddress });
        Assert.Equal(VisionErrorKind.Network, (await slow.CheckKeyAsync(KeyA)).Kind);
        Assert.Equal(VisionErrorKind.Network, (await Assert.ThrowsAsync<VisionApiException>(() => down.DetectTextAsync(KeyA, [1], false))).Kind);

        var handler = new Handler(r => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(r.RequestUri!.AbsolutePath.EndsWith("files:annotate")
                ? "{\"responses\":[{\"responses\":[{\"fullTextAnnotation\":{\"text\":\"pdf metni\"}}],\"totalPages\":3}]}"
                : "{\"responses\":[{\"fullTextAnnotation\":{\"text\":\"görüntü metni\"}}]}")
        });
        var api = new GoogleVisionRestApi(new HttpClient(handler) { BaseAddress = GoogleVisionRestApi.BaseAddress });
        Assert.Equal("görüntü metni", await api.DetectTextAsync(KeyA, [1, 2], false));
        Assert.Equal("pdf metni", await api.DetectTextAsync(KeyA, [1, 2], true));
        Assert.Contains("DOCUMENT_TEXT_DETECTION", handler.Requests[0].Body);
        Assert.Equal("https://vision.googleapis.com/v1/files:annotate", handler.Requests[1].Url);
        Assert.Contains("\"pages\":[1]", handler.Requests[1].Body);
        Assert.Contains("application/pdf", handler.Requests[1].Body);
        Assert.All(handler.Requests, r => Assert.Equal(KeyA, r.ApiKey));

        // Okuma yanıtındaki görüntü hatası da sınıflandırılır.
        var denied = new GoogleVisionRestApi(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"responses\":[{\"error\":{\"code\":7,\"message\":\"requires billing to be enabled\"}}]}") }))
            { BaseAddress = GoogleVisionRestApi.BaseAddress });
        Assert.Equal(VisionErrorKind.BillingDisabled, (await Assert.ThrowsAsync<VisionApiException>(() => denied.DetectTextAsync(KeyA, [1], false))).Kind);
    }

    // ---------- yardımcılar ----------

    private static async Task<(DbContextOptions<ApplicationDbContext>, Guid, Guid)> TwoTenantsAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        platform.Tenants.AddRange(new Core.Entities.Tenant { Id = a, Slug = "vision-a", Name = "A", IsActive = true },
            new Core.Entities.Tenant { Id = b, Slug = "vision-b", Name = "B", IsActive = true });
        await platform.SaveChangesAsync();
        return (options, a, b);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }

    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed class FakeApi : IGoogleVisionApi
    {
        public List<(string Key, bool Pdf)> Calls { get; } = [];
        public string? Text { get; set; }
        public VisionErrorKind Fail { get; set; }

        public Task<string?> DetectTextAsync(string apiKey, byte[] content, bool isPdf, CancellationToken cancellationToken = default)
        {
            Calls.Add((apiKey, isPdf));
            if (Fail != VisionErrorKind.None) throw new VisionApiException(Fail, 403);
            return Task.FromResult(Text);
        }

        public Task<VisionKeyCheck> CheckKeyAsync(string apiKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(VisionErrorMapper.Check(VisionErrorKind.None, 200));
    }

    private sealed record Sent(string Url, string? ApiKey, string Body);

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new Sent(request.RequestUri!.ToString(),
                request.Headers.TryGetValues("x-goog-api-key", out var values) ? values.Single() : null,
                request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }
}
