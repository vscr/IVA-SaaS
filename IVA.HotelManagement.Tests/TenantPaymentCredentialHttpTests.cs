extern alias WebHost;
using System.Net;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string SyntheticApiKey = "synthetic-api-key-aaaa";
    private const string SyntheticSecret = "synthetic-secret-value";

    private static async Task<IyzicoSettings> HotelIyzico(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return scope.ServiceProvider.GetRequiredService<IOptions<IyzicoSettings>>().Value;
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformIyzicoFormKeepsEachHotelsCredentialsEncryptedAndSeparate()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: Fake(new FakeVerifier()));
        var a = await HotelAsync(host, "iyzico-a"); var b = await HotelAsync(host, "iyzico-b");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            await catalog.SetModulesAsync(a.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
            await catalog.SetModulesAsync(b.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        }
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{a.Id}"; var action = detail + "/PaymentProvider";

        Assert.Contains("Ödeme sağlayıcısı ayarlı değil", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail)));

        Dictionary<string, string> Form(string key, string secret, string environment = "sandbox") => new()
        { ["apiKey"] = key, ["secretKey"] = secret, ["environment"] = environment, ["enabled"] = "true" };
        using (var missing = await IsolatedSaasHost.PostAsync(platform, detail, action, Form(SyntheticApiKey, "")))
            Assert.Contains("gizli anahtar gereklidir", WebUtility.HtmlDecode(await missing.Content.ReadAsStringAsync()));
        using (var forged = await IsolatedSaasHost.PostAsync(platform, detail, action, Form(SyntheticApiKey, SyntheticSecret, "https://attacker.example")))
            Assert.Contains("Geçerli bir iyzico ortamı", WebUtility.HtmlDecode(await forged.Content.ReadAsStringAsync()));
        Assert.False((await HotelIyzico(host, a)).IsEnabled);

        using (await IsolatedSaasHost.PostAsync(platform, detail, action, Form(SyntheticApiKey, SyntheticSecret))) { }

        var savedA = await HotelIyzico(host, a);
        Assert.True(savedA.IsEnabled); Assert.Equal(SyntheticSecret, savedA.SecretKey); Assert.Equal("https://sandbox-api.iyzipay.com", savedA.BaseUrl);
        var savedB = await HotelIyzico(host, b);
        Assert.False(savedB.IsEnabled); Assert.Empty(savedB.ApiKey); Assert.Empty(savedB.SecretKey);

        using var guestA = host.Client(a.Host); using var guestB = host.Client(b.Host);
        Assert.Contains("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(guestA, "/Reservation/Create"));
        Assert.DoesNotContain("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(guestB, "/Reservation/Create"));

        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.DoesNotContain(SyntheticSecret, page); Assert.DoesNotContain(SyntheticApiKey, page);
        Assert.DoesNotContain("Ödeme sağlayıcısı ayarlı değil", page);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var row = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantIntegrationCredentials
                .AsNoTracking().SingleAsync(c => c.Section == TenantIntegrationStore.IyzicoSection);
            Assert.DoesNotContain(SyntheticSecret, row.ProtectedPayload); Assert.DoesNotContain(SyntheticApiKey, row.ProtectedPayload);
        }

        // Boş anahtarlar mevcut değeri korur; ortam ve açık/kapalı değişebilir.
        using (await IsolatedSaasHost.PostAsync(platform, detail, action, new() { ["apiKey"] = "", ["secretKey"] = "", ["environment"] = "live", ["confirmLive"] = "true" })) { }
        var switched = await HotelIyzico(host, a);
        Assert.False(switched.IsEnabled); Assert.Equal(SyntheticSecret, switched.SecretKey); Assert.Equal("https://api.iyzipay.com", switched.BaseUrl);
        Assert.DoesNotContain("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(guestA, "/Reservation/Create"));

        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(detail)).StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OnlinePaymentStateIsTheSameOnEveryGuestAndStaffSurface()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: Fake(new FakeVerifier()));
        var ready = await HotelAsync(host, "pay-ready"); var unready = await HotelAsync(host, "pay-unready"); var standard = await HotelAsync(host, "pay-standard");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            await catalog.SetModulesAsync(ready.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
            await catalog.SetModulesAsync(unready.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        }
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{ready.Id}";
        using (await IsolatedSaasHost.PostAsync(platform, detail, detail + "/PaymentProvider", new()
            { ["apiKey"] = SyntheticApiKey, ["secretKey"] = SyntheticSecret, ["environment"] = "sandbox", ["enabled"] = "true" })) { }

        async Task<bool> Available(Hotel hotel)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            return await scope.ServiceProvider.GetRequiredService<IOnlinePaymentAvailability>().IsAvailableAsync();
        }
        foreach (var (hotel, expected) in new[] { (ready, true), (unready, false), (standard, false) })
        {
            Assert.Equal(expected, await Available(hotel));
            using var guest = host.Client(hotel.Host);
            var form = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
            Assert.Equal(expected, form.Contains("value=\"CreditCard\""));
            Assert.Equal(expected, (await IsolatedSaasHost.PageAsync(guest, "/")).Contains("Ödeme yöntemleri"));

            using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
            var settings = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/PaymentMethods"));
            Assert.Contains(expected ? "Açık · misafirler" : hotel == unready ? "Hazır değil ·" : "Kapalı · misafire", settings);
        }

        // Yetkili ama sağlayıcısı hazır olmayan otelde bağlantı, reddedilen bir ödeme özeti değil yok sayfasıdır.
        using var unreadyGuest = host.Client(unready.Host);
        Assert.Equal(HttpStatusCode.NotFound, (await unreadyGuest.GetAsync("/Payment/Checkout/1?t=x")).StatusCode);
    }

    [Fact]
    public async Task UnsupportedOrUnconfiguredProviderMeansUnavailableWithoutThrowing()
    {
        var granted = Stub.For<IModuleService>(_ => Task.FromResult(true));
        var denied = Stub.For<IModuleService>(_ => Task.FromResult(false));
        IPaymentServiceFactory Factory(bool? configured) => Stub.For<IPaymentServiceFactory>(_ => configured is { } value
            ? Stub.For<IPaymentService>(_ => value)
            : throw new NotSupportedException());
        Assert.True(await new OnlinePaymentAvailability(granted, Factory(true)).IsAvailableAsync());
        Assert.False(await new OnlinePaymentAvailability(granted, Factory(false)).IsAvailableAsync());
        Assert.False(await new OnlinePaymentAvailability(granted, Factory(null)).IsAvailableAsync());
        Assert.False(await new OnlinePaymentAvailability(denied, Factory(true)).IsAvailableAsync());
    }

    [Fact]
    public async Task DisabledIyzicoRefusesNewChargesButStillReachesCredentialChecksForExistingPayments()
    {
        var provider = new IVA.HotelManagement.Infrastructure.Services.IyzicoPaymentService(Options.Create(new IyzicoSettings
            { IsEnabled = false, ApiKey = "", SecretKey = "", BaseUrl = "https://sandbox-api.iyzipay.com" }));
        Assert.False(provider.IsConfigured);
        // Anahtar yoksa iade kapalıdır ama sebep "kapalı" değil "anahtar yok"tur: kapatma tek başına iadeyi engellemez.
        var refund = await provider.RefundAsync(new IVA.HotelManagement.Core.DTOs.PaymentRefundRequestDto { ProviderPaymentId = "1" });
        Assert.Contains("API bilgileri", refund.ErrorMessage);

        var keyed = new IVA.HotelManagement.Infrastructure.Services.IyzicoPaymentService(Options.Create(new IyzicoSettings
            { IsEnabled = false, ApiKey = "synthetic", SecretKey = "synthetic", BaseUrl = "https://sandbox-api.iyzipay.com" }));
        Assert.False(keyed.IsConfigured);
        var noPayment = await keyed.RefundAsync(new IVA.HotelManagement.Core.DTOs.PaymentRefundRequestDto());
        Assert.Contains("paymentId", noPayment.ErrorMessage);
    }

    // Ödeme Yöntemleri P-a (16.11.2026, Sanal POS tasarımı §2.2, §6): POS anahtarlarını yalnız platform girer. Otel sahibi
    // panelde yalnız durumu görür (anahtarsız) ve kartla ödemeyi şifresiyle duraklatır / yeniden açır; panelden anahtar isteği
    // 403 alır. Her değişiklik denetim satırı yazar ve otel sahibine "Ödeme ayarları değiştirildi" e-postası gider. Eski
    // ödemeler alındıkları hesapla işlenir.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformAloneEntersPosKeysAndOwnerOnlyPausesWithPassword()
    {
        var verifier = new FakeVerifier(); var email = new CapturingEmail();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        { Fake(verifier)(services); services.AddSingleton<IEmailService>(email); });
        var hotel = await HotelAsync(host, "iyzico-owner");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{hotel.Id}"; var platformAction = detail + "/PaymentProvider";
        Dictionary<string, string> PlatformForm(string key, string provider = "iyzico", string environment = "sandbox", bool confirm = false)
        {
            var form = new Dictionary<string, string> { ["provider"] = provider, ["apiKey"] = key, ["secretKey"] = SyntheticSecret + key,
                ["environment"] = environment, ["enabled"] = "true" };
            if (confirm) form["confirmLive"] = "true";
            return form;
        }

        using (await IsolatedSaasHost.PostAsync(platform, detail, platformAction, PlatformForm(SyntheticApiKey))) { }
        var first = await HotelIyzico(host, hotel);
        Assert.True(first.IsEnabled);
        Assert.Equal(PaymentProviders.Iyzico, await SettingAsync(host, hotel, PaymentProviders.SettingKey));
        Assert.Contains(email.Sent, m => m.To.Equals(hotel.Email, StringComparison.OrdinalIgnoreCase) && m.Subject == "Ödeme ayarları değiştirildi");

        // Banka bilgisi olmayan NestPay isteği hiçbir şey yazmaz.
        using (var nestPay = await IsolatedSaasHost.PostAsync(platform, detail, platformAction, PlatformForm("nestpay-synthetic-key", "nestpay")))
            Assert.Contains("Yapılandırılmış listeden", WebUtility.HtmlDecode(await nestPay.Content.ReadAsStringAsync()));
        Assert.Equal(SyntheticApiKey, (await HotelIyzico(host, hotel)).ApiKey);
        var platformPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Contains("NestPay", platformPage); Assert.Contains("name=\"provider\" value=\"nestpay\"", platformPage);
        Assert.Contains("sonu " + SyntheticApiKey[^4..], platformPage);
        Assert.DoesNotContain(SyntheticApiKey, platformPage); Assert.DoesNotContain(SyntheticSecret, platformPage);

        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        const string page = "/Admin/PaymentMethods";
        var ownerPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        Assert.DoesNotContain("paymentProviderForm", ownerPage);
        Assert.DoesNotContain("name=\"apiKey\"", ownerPage); Assert.DoesNotContain("name=\"secretKey\"", ownerPage);
        Assert.DoesNotContain(SyntheticApiKey, ownerPage); Assert.DoesNotContain(SyntheticSecret, ownerPage);
        Assert.Contains("Sağlayıcı", ownerPage); Assert.Contains("iyzico", ownerPage);
        Assert.Contains("Açık · misafirler", ownerPage); Assert.Contains("Kartla ödemeyi duraklat", ownerPage);

        // Eski anahtar formuna gönderim: 403, hiçbir şey değişmez.
        using (var forged = await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdatePaymentProvider", new()
            { ["apiKey"] = "owner-forged-key", ["secretKey"] = "owner-forged-secret", ["environment"] = "live", ["enabled"] = "true",
              ["confirmLive"] = "true", ["currentPassword"] = IsolatedSaasHost.Password, ["returnTab"] = "odeme" }))
            Assert.Equal(HttpStatusCode.Forbidden, forged.StatusCode);
        Assert.Equal(SyntheticApiKey, (await HotelIyzico(host, hotel)).ApiKey);
        Assert.Equal("https://sandbox-api.iyzipay.com", (await HotelIyzico(host, hotel)).BaseUrl);

        Dictionary<string, string> Pause(bool enabled, string password) => new()
        { ["enabled"] = enabled ? "true" : "false", ["currentPassword"] = password, ["returnTab"] = "odeme" };
        using (await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdateCardPayment", Pause(false, "wrong-password"))) { }
        Assert.True((await HotelIyzico(host, hotel)).IsEnabled);

        var sentBefore = email.Sent.Count;
        using (await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdateCardPayment", Pause(false, IsolatedSaasHost.Password))) { }
        var paused = await HotelIyzico(host, hotel);
        Assert.False(paused.IsEnabled); Assert.Equal(SyntheticApiKey, paused.ApiKey); Assert.Equal(first.SecretKey, paused.SecretKey);
        Assert.True(email.Sent.Count > sentBefore);
        using var guest = host.Client(hotel.Host);
        Assert.DoesNotContain("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));
        ownerPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        Assert.Contains("Duraklatıldı ·", ownerPage); Assert.Contains("Kartla ödemeyi yeniden aç", ownerPage);

        using (await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdateCardPayment", Pause(true, IsolatedSaasHost.Password))) { }
        Assert.True((await HotelIyzico(host, hotel)).IsEnabled);
        Assert.Contains("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));

        // Platform yeni hesap girer: önceki hesap arşivlenir, eski ödemeler onunla işlenir.
        using (await IsolatedSaasHost.PostAsync(platform, detail, platformAction, PlatformForm("second-account-key", environment: "live"))) { }
        Assert.Equal("https://sandbox-api.iyzipay.com", (await HotelIyzico(host, hotel)).BaseUrl);
        using (await IsolatedSaasHost.PostAsync(platform, detail, platformAction, PlatformForm("second-account-key", environment: "live", confirm: true))) { }
        Assert.Equal("second-account-key", (await HotelIyzico(host, hotel)).ApiKey);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var audits = await db.PaymentCredentialAudits.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            Assert.Equal(4, audits.Count); // platform, duraklat, aç, platform (yanlış şifre, NestPay ve onaysız canlı yazmaz)
            Assert.Equal(new[] { PaymentCredentialAudit.SourcePlatform, PaymentCredentialAudit.SourceOwner, PaymentCredentialAudit.SourceOwner,
                PaymentCredentialAudit.SourcePlatform }, audits.Select(a => a.Source));
            Assert.True(audits[1].EnabledChanged); Assert.False(audits[1].KeysChanged); Assert.False(audits[1].Enabled);
            Assert.Equal(hotel.Email, audits[1].ActorEmail, ignoreCase: true);
            Assert.DoesNotContain(audits, a => a.ApiKeyEnding == SyntheticApiKey);

            var factory = scope.ServiceProvider.GetRequiredService<IPaymentServiceFactory>();
            var oldRef = IVA.HotelManagement.Infrastructure.Services.IyzicoPaymentService.AccountRefFor(first)!;
            Assert.NotEqual(oldRef, factory.GetActiveProvider().AccountRef);
            Assert.Equal(oldRef, factory.GetProviderFor(oldRef).AccountRef);
            Assert.Equal(factory.GetActiveProvider().AccountRef, factory.GetProviderFor(null).AccountRef);
            Assert.Null(factory.GetProviderFor("unknown").AccountRef);
        }
    }

    // Sayfa rol görünümü: yönetici durumu görür ama duraklatamaz (403); personel ayarlar ekranına giremez.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentMethodsPageShowsStatusToAdministratorsAndTurnsStaffAway()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: Fake(new FakeVerifier()));
        var hotel = await HotelAsync(host, "pay-roles");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        using (var platform = host.Client(IsolatedSaasHost.PlatformHost))
        {
            await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
            var detail = $"/Platform/{hotel.Id}";
            using (await IsolatedSaasHost.PostAsync(platform, detail, detail + "/PaymentProvider", new()
                { ["apiKey"] = SyntheticApiKey, ["secretKey"] = SyntheticSecret, ["environment"] = "sandbox", ["enabled"] = "true" })) { }
        }

        using var client = host.Client(hotel.Host);
        await MembershipAndLoginAsync(host, hotel, client, TenantRole.Administrator);
        const string page = "/Admin/PaymentMethods";
        var adminPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(client, page));
        Assert.Contains("Sağlayıcı", adminPage); Assert.Contains("yalnız otel sahibi", adminPage);
        Assert.DoesNotContain("data-pay-pause", adminPage); Assert.DoesNotContain(SyntheticApiKey, adminPage);
        using (var denied = await IsolatedSaasHost.PostAsync(client, page, page + "/UpdateCardPayment", new()
            { ["enabled"] = "false", ["currentPassword"] = IsolatedSaasHost.Password, ["returnTab"] = "odeme" }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.True((await HotelIyzico(host, hotel)).IsEnabled);

        // Yönetici yöntem kartlarını kaydedebilir (ayar yetkisi): havale açılır, misafir sihirbazında görünür.
        using (await IsolatedSaasHost.PostAsync(client, page, page + "/UpdateBankTransfer", new()
            { ["enabled"] = "true", ["bankName"] = "Synthetic Bank", ["bankIban"] = "TR330006100519786457841326", ["bankAccountHolder"] = "Synthetic", ["returnTab"] = "odeme" })) { }
        using var guest = host.Client(hotel.Host);
        Assert.Contains("value=\"BankTransfer\"", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));

        await MembershipAndLoginAsync(host, hotel, client, TenantRole.Staff);
        using var staff = await client.GetAsync(page);
        Assert.Equal(HttpStatusCode.Redirect, staff.StatusCode);
        Assert.Contains("AccessDenied", staff.Headers.Location!.OriginalString);
    }

    // Havale anahtarı (payment_bank_transfer_enabled): ayar yoksa eski davranış (IBAN varsa misafire açık); kapatınca IBAN
    // durur ama misafir sihirbazında havale ve hesap bilgisi görünmez, yayın kontrolü de ödeme yolu saymaz.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BankTransferSwitchHidesTheMethodFromGuestsWithoutDeletingTheIban()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "pay-bank");
        const string iban = "TR33 0006 1005 1978 6457 8413 26";
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync("payment_bank_iban", iban);
        }
        async Task<bool> PaymentReady()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var result = await scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Services.PublishReadinessService>().EvaluateAsync();
            return result.Items.Single(i => i.Key == "payment").Ok;
        }

        using var guest = host.Client(hotel.Host);
        var wizard = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.Contains("value=\"BankTransfer\"", wizard); Assert.Contains(iban, wizard);
        Assert.Null(await SettingAsync(host, hotel, PaymentMethods.BankTransferEnabledSettingKey));
        Assert.True(await PaymentReady());

        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        const string page = "/Admin/PaymentMethods";
        Assert.Contains("Misafirleriniz şu yollarla ödeyebilir", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page)));
        Dictionary<string, string> Bank(bool enabled) => new()
        { ["enabled"] = enabled ? "true" : "false", ["bankName"] = "Synthetic Bank", ["bankIban"] = iban, ["bankAccountHolder"] = "Synthetic", ["returnTab"] = "odeme" };
        using (await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdateBankTransfer", Bank(false))) { }

        wizard = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.DoesNotContain("value=\"BankTransfer\"", wizard); Assert.DoesNotContain(iban, wizard);
        Assert.Equal(iban, await SettingAsync(host, hotel, "payment_bank_iban"));
        Assert.Equal("false", await SettingAsync(host, hotel, PaymentMethods.BankTransferEnabledSettingKey));
        Assert.False(await PaymentReady());
        Assert.Contains("site yayına alınamaz", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page)));

        using (await IsolatedSaasHost.PostAsync(owner, page, page + "/UpdateBankTransfer", Bank(true))) { }
        Assert.Contains("value=\"BankTransfer\"", await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create"));
        Assert.True(await PaymentReady());
    }

    private static async Task<string?> SettingAsync(IsolatedSaasHost host, Hotel hotel, string key)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings.AsNoTracking()
            .Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
    }

    private sealed class CapturingEmail : IEmailService
    {
        public System.Collections.Concurrent.ConcurrentQueue<(string To, string Subject)> Queue { get; } = new();
        public IReadOnlyList<(string To, string Subject)> Sent => Queue.ToArray();
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        { Queue.Enqueue((toEmail, subject)); return Task.FromResult<(bool, string?)>((true, null)); }
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    }

    [Fact]
    public async Task OnlyTheHotelOwnerMayChangePaymentKeys()
    {
        // 16.11.2026: otel sahibi de dahil kimse panelden anahtar değiştiremez; istek 403 alır.
        var services = new ServiceCollection();
        services.AddSingleton(Stub.For<ITenantContext>(m => m.Name switch
        {
            "get_IsResolved" => true,
            "get_Role" => (TenantRole?)TenantRole.Owner,
            _ => new TenantIdentity(Guid.NewGuid(), "synthetic", "Synthetic")
        }));
        var controller = new IVA.HotelManagement.Web.Controllers.Admin.SiteSettingsController(null!, null!, null!, null!, null!)
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services.BuildServiceProvider() } }
        };
        var result = await controller.UpdatePaymentProvider(SyntheticApiKey, SyntheticSecret, "sandbox", true, false, IsolatedSaasHost.Password, null, "odeme");
        Assert.Equal(403, Assert.IsType<Microsoft.AspNetCore.Mvc.StatusCodeResult>(result).StatusCode);
    }

    private sealed class FakeVerifier : IIyzicoCredentialVerifier
    {
        public string? Rejection { get; set; }
        public Task<string?> CheckAsync(IyzicoSettings settings, CancellationToken ct = default) => Task.FromResult(Rejection);
    }

    private static Action<IServiceCollection> Fake(FakeVerifier verifier) =>
        services => services.AddSingleton<IIyzicoCredentialVerifier>(verifier);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task IyzicoCredentialsCannotBeSavedUntilThePackageGrantsOnlinePayment()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: Fake(new FakeVerifier()));
        var hotel = await HotelAsync(host, "iyzico-standard");
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{hotel.Id}";
        Assert.DoesNotContain("/PaymentProvider", await IsolatedSaasHost.PageAsync(platform, detail));
        using (var denied = await IsolatedSaasHost.PostAsync(platform, detail, detail + "/PaymentProvider", new()
            { ["apiKey"] = SyntheticApiKey, ["secretKey"] = SyntheticSecret, ["environment"] = "sandbox", ["enabled"] = "true" }))
            Assert.Contains("online ödemeyi açın", WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        Assert.False((await HotelIyzico(host, hotel)).IsEnabled);
    }
}
