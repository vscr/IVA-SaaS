using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using Microsoft.Extensions.Configuration;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Ödeme Yöntemleri sayfası ve sağlayıcı katmanı (P-a, Sanal POS tasarımı §2–§3, §9). Veritabanısız: havale anahtarı kuralı,
// kart bazlı kayıt, panelden anahtar isteğinin 403'ü, fabrikanın sağlayıcı seçimi ve sağlayıcıdan bağımsız arşiv.
public sealed class PaymentMethodsPageTests
{
    private const string ValidIban = "TR330006100519786457841326";
    private const string ValidIbanFormatted = "TR33 0006 1005 1978 6457 8413 26";

    // ── Havale anahtarı: ayar yoksa eski davranış (IBAN varsa açık) ──

    [Fact]
    public void BankTransferIsOfferedByIbanUntilTheSwitchIsTurnedOff()
    {
        var legacy = new Dictionary<string, string?> { ["payment_bank_iban"] = ValidIbanFormatted };
        Assert.Contains(PaymentMethods.BankTransfer, PaymentMethods.OfflineOffered(legacy));
        Assert.True(PaymentMethods.BankTransferSwitchOn(legacy));

        var off = new Dictionary<string, string?>(legacy) { [PaymentMethods.BankTransferEnabledSettingKey] = "false" };
        Assert.DoesNotContain(PaymentMethods.BankTransfer, PaymentMethods.OfflineOffered(off));

        var on = new Dictionary<string, string?>(legacy) { [PaymentMethods.BankTransferEnabledSettingKey] = "true" };
        Assert.Contains(PaymentMethods.BankTransfer, PaymentMethods.OfflineOffered(on));

        // Anahtar açık ama IBAN yok: sunulmaz.
        var noIban = new Dictionary<string, string?> { [PaymentMethods.BankTransferEnabledSettingKey] = "true" };
        Assert.DoesNotContain(PaymentMethods.BankTransfer, PaymentMethods.OfflineOffered(noIban));
    }

    [Fact]
    public void PublishReadinessFollowsTheBankTransferSwitch()
    {
        var settings = new Dictionary<string, string?>
        {
            ["payment_bank_iban"] = ValidIbanFormatted, [PaymentMethods.BankTransferEnabledSettingKey] = "false"
        };
        var blocked = PublishReadiness.Evaluate(new PublishReadinessSnapshot { OfflinePaymentMethods = PaymentMethods.OfflineOffered(settings) });
        Assert.False(blocked.Items.Single(i => i.Key == "payment").Ok);

        settings.Remove(PaymentMethods.BankTransferEnabledSettingKey);
        var open = PublishReadiness.Evaluate(new PublishReadinessSnapshot { OfflinePaymentMethods = PaymentMethods.OfflineOffered(settings) });
        Assert.True(open.Items.Single(i => i.Key == "payment").Ok);

        var state = PaymentMethodsState.From(new Dictionary<string, string?>(), onlineAvailable: false, cardPaused: false);
        Assert.False(state.AnyOffered);
        Assert.True(PaymentMethodsState.From(settings, false, false).AnyOffered);
    }


    [Fact]
    public async Task AgencyApprovalHoursDefaultValidateAndPreserveOmittedValue()
    {
        var (controller, settings) = Create();
        Assert.Equal(24, AgencyApprovalTimeout.Hours(settings.Values));
        var saved = await Json(controller.UpdatePaymentTimeouts(30, 2, 6, "odeme", agencyHours: 48));
        Assert.True(saved.GetProperty("ok").GetBoolean());
        Assert.Equal("48", settings.Values[AgencyApprovalTimeout.SettingKey]);
        await controller.UpdatePaymentTimeouts(30, 2, 6, "odeme");
        Assert.Equal("48", settings.Values[AgencyApprovalTimeout.SettingKey]);
        foreach (var value in new[] { 0, -1, AgencyApprovalTimeout.MaxHours + 1 })
        {
            var invalid = await Json(controller.UpdatePaymentTimeouts(99, 20, 30, "odeme", value));
            Assert.False(invalid.GetProperty("ok").GetBoolean());
            Assert.Equal("48", settings.Values[AgencyApprovalTimeout.SettingKey]);
            Assert.Equal("30", settings.Values["reservation_timeout_creditcard_minutes"]);
        }
    }

    // ── Kart bazlı kayıt ──

    [Fact]
    public async Task BankTransferCannotBeOpenedWithoutAValidTurkishIban()
    {
        var (controller, settings) = Create();

        var noIban = await Json(controller.UpdateBankTransfer(true, "Ziraat", "", "Otel A", "odeme"));
        Assert.False(noIban.GetProperty("ok").GetBoolean());
        Assert.Contains("IBAN girin", noIban.GetProperty("message").GetString());
        Assert.Empty(settings.Values);

        var badChecksum = await Json(controller.UpdateBankTransfer(true, "Ziraat", "TR000000000000000000000000", "Otel A", "odeme"));
        Assert.False(badChecksum.GetProperty("ok").GetBoolean());
        var foreign = await Json(controller.UpdateBankTransfer(true, "Ziraat", "DE89370400440532013000", "Otel A", "odeme"));
        Assert.Contains("TR ile başlamalı", foreign.GetProperty("message").GetString());
        var shortIban = await Json(controller.UpdateBankTransfer(true, "Ziraat", "TR33 0006 1005", "Otel A", "odeme"));
        Assert.False(shortIban.GetProperty("ok").GetBoolean());
        Assert.Empty(settings.Values);

        var saved = await Json(controller.UpdateBankTransfer(true, " Ziraat ", ValidIban.ToLowerInvariant(), " Otel A ", "odeme"));
        Assert.True(saved.GetProperty("ok").GetBoolean());
        Assert.Equal(ValidIbanFormatted, settings.Values["payment_bank_iban"]);
        Assert.Equal("Ziraat", settings.Values["payment_bank_name"]);
        Assert.Equal("true", settings.Values[PaymentMethods.BankTransferEnabledSettingKey]);
        Assert.True(saved.GetProperty("payment").GetProperty("bankOffered").GetBoolean());
        Assert.True(saved.GetProperty("payment").GetProperty("anyOffered").GetBoolean());
    }

    [Fact]
    public async Task TurningBankTransferOffKeepsTheIbanAndHidesItFromGuests()
    {
        var (controller, settings) = Create();
        // Eski kayıtlı (sağlaması tutmayan) IBAN değişmeden gelirse yeniden denetlenmez: otel anahtarı kapatabilir.
        settings.Values["payment_bank_iban"] = "TR000000000000000000000000";

        var off = await Json(controller.UpdateBankTransfer(false, "Ziraat", "TR00 0000 0000 0000 0000 0000 00", "Otel A", "odeme"));
        Assert.True(off.GetProperty("ok").GetBoolean());
        Assert.Equal("TR000000000000000000000000", settings.Values["payment_bank_iban"]);
        Assert.Equal("false", settings.Values[PaymentMethods.BankTransferEnabledSettingKey]);
        Assert.False(off.GetProperty("payment").GetProperty("bankOffered").GetBoolean());
        Assert.True(off.GetProperty("payment").GetProperty("hasIban").GetBoolean());
        Assert.DoesNotContain(PaymentMethods.BankTransfer, PaymentMethods.OfflineOffered(settings.Values));
    }

    [Fact]
    public async Task PayAtHotelAndWesternUnionSaveTheirOwnCards()
    {
        var (controller, settings) = Create();
        var hotel = await Json(controller.UpdatePayAtHotel(true, "odeme"));
        Assert.True(hotel.GetProperty("payment").GetProperty("payAtHotel").GetBoolean());
        Assert.Equal("true", settings.Values[PaymentMethods.PayAtHotelSettingKey]);
        Assert.False(settings.Values.ContainsKey("payment_bank_iban"));

        var wu = await Json(controller.UpdateWesternUnion(" Ali Veli ", "Turkey", "not", null, null, "odeme"));
        Assert.True(wu.GetProperty("payment").GetProperty("westernUnion").GetBoolean());
        Assert.Equal("Ali Veli", settings.Values["payment_wu_receiver_name"]);
    }

    [Fact]
    public async Task PanelKeyFormIsGoneAndAnyKeyPostIsForbidden()
    {
        var (controller, settings) = Create();
        var result = await controller.UpdatePaymentProvider("synthetic-api-key", "synthetic-secret", "live", true, true, "password", null, "odeme");
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Empty(settings.Values);

        // Duraklat / aç yalnız otel sahibinindir; bağlamı olmayan istek 403 alır.
        var pause = await controller.UpdateCardPayment(false, "password", null, "odeme");
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(pause).StatusCode);

        var view = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(),
            "IVA.HotelManagement.Web", "Views", "Admin", "SiteSettings", "_PaymentMethods.cshtml"));
        Assert.DoesNotContain("apiKey", view);
        Assert.DoesNotContain("secretKey", view);
        Assert.DoesNotContain("UpdatePaymentProvider", view);
        Assert.DoesNotContain("style=", view);
        Assert.DoesNotContain("<script>", view);
    }

    [Fact]
    public async Task OnlyThePlatformChoosesThePaymentProvider()
    {
        var service = new IVA.HotelManagement.Application.Services.SiteSettingService(null!);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SetValueAsync(PaymentProviders.SettingKey, PaymentProviders.NestPay));
    }

    // ── Sağlayıcı katmanı ──

    [Theory]
    [InlineData(null, "Iyzico")]
    [InlineData("iyzico", "Iyzico")]
    [InlineData(" IYZICO ", "Iyzico")]
    public void FactoryUsesTheHotelsSelectionAndDefaultsToIyzico(string? selection, string expected)
    {
        var factory = Factory(selection, out _);
        var provider = factory.GetActiveProvider();
        Assert.IsType<IyzicoPaymentService>(provider);
        Assert.Equal(expected, provider.ProviderName);
        Assert.Equal(PaymentCheckoutKind.Embedded, provider.CheckoutKind);
    }

    [Fact]
    public void FactoryFallsBackToTheDeploymentSettingAndFailsClosedForUnbuiltProviders()
    {
        Assert.IsType<IyzicoPaymentService>(Factory(null, out _, deployment: "Iyzico").GetActiveProvider());
        Assert.Throws<NotSupportedException>(() => Factory(null, out _, deployment: "PayTR").GetActiveProvider());
        // NestPay seçilebilir; bilgiler yoksa yeni ödeme kapalı kalır.
        Assert.False(Factory(PaymentProviders.NestPay, out _).GetActiveProvider().IsConfigured);
    }

    [Fact]
    public async Task ArchiveIsProviderNeutralAndOldPaymentsKeepTheirAccount()
    {
        var factory = Factory(PaymentProviders.NestPay, out var archive);
        var oldIyzico = new IyzicoSettings { ApiKey = "old-synthetic-key", SecretKey = "old-synthetic-secret", BaseUrl = "https://sandbox-api.iyzipay.com" };
        var oldRef = IyzicoPaymentService.AccountRefFor(oldIyzico)!;
        archive.Rows[TenantIntegrationStore.ArchiveSection(PaymentProviders.Iyzico, oldRef)] = oldIyzico;

        // Seçim NestPay'e geçmiş olsa da eski iyzico ödemesi iyzico arşiv hesabıyla işlenir.
        var forOld = factory.GetProviderFor(oldRef);
        Assert.IsType<IyzicoPaymentService>(forOld);
        Assert.Equal(oldRef, forOld.AccountRef);
        Assert.Equal((PaymentProviders.Iyzico, oldRef), archive.Requests.Single());

        // Otelin şu anki iyzico hesabı arşivden okunmaz.
        var current = factory.GetProviderFor(CurrentIyzicoRef);
        Assert.Equal(CurrentIyzicoRef, current.AccountRef);
        Assert.Single(archive.Requests);

        // Arşivde olmayan iyzico hesabı boş hesaptır: sağlayıcıya gitmez.
        Assert.Null(factory.GetProviderFor("unknown").AccountRef);

        // NestPay (np:) ödemesi NestPay'e gider; bulunamayan hesap dışarı istek göndermez.
        var nestPay = factory.GetProviderFor("np:isbank:700100000:test");
        Assert.Equal(PaymentProviders.NestPayName, nestPay.ProviderName);
        Assert.False(nestPay.IsConfigured);
        Assert.Null(nestPay.AccountRef);
        Assert.False((await nestPay.RefundAsync(new PaymentRefundRequestDto { ProviderPaymentId = "1" })).Success);
        Assert.False((await nestPay.VerifyCallbackAsync(new Dictionary<string, string?>(), new Core.Entities.Payment())).Success);
        Assert.False((await nestPay.QueryStatusAsync("oid")).Success);

        // A prior NestPay account is still selected from its archive after switching the active POS back to iyzico.
        var reverse = Factory(PaymentProviders.Iyzico, out var reverseArchive);
        var oldNestPay = NestPayTests.Settings("OLDNP001"); oldNestPay.IsEnabled = false;
        var nestPayRef = NestPayPaymentService.AccountRefFor(oldNestPay)!;
        reverseArchive.Rows[TenantIntegrationStore.ArchiveSection(PaymentProviders.NestPay, nestPayRef)] = oldNestPay;
        var archivedNestPay = reverse.GetProviderFor(nestPayRef);
        Assert.IsType<NestPayPaymentService>(archivedNestPay);
        Assert.Equal(nestPayRef, archivedNestPay.AccountRef);
        Assert.Equal((PaymentProviders.NestPay, nestPayRef), reverseArchive.Requests.Single());
        Assert.True((await archivedNestPay.VerifyCallbackAsync(NestPayTests.Callback(settings: oldNestPay),
            new Core.Entities.Payment { ConversationId = "order-1", Amount = 95.93m, Currency = "TRY" })).Success);

        Assert.Equal("Iyzico@abc", TenantIntegrationStore.ArchiveSection("iyzico", "abc"));
        Assert.Equal("Iyzico@abc", TenantIntegrationStore.IyzicoArchiveSection("abc"));
        Assert.Equal("NestPay@np:x", TenantIntegrationStore.ArchiveSection("NestPay", "np:x"));
        Assert.Equal(PaymentProviders.NestPay, PaymentProviders.FromAccountRef("np:x"));
        Assert.Equal(PaymentProviders.Iyzico, PaymentProviders.FromAccountRef(oldRef));
    }

    [Fact]
    public async Task IyzicoKeepsItsTokenCallbackPathAndNewMembersFailClosed()
    {
        IPaymentService iyzico = new IyzicoPaymentService(Options.Create(new IyzicoSettings()));
        Assert.Equal(PaymentCheckoutKind.Embedded, iyzico.CheckoutKind);
        Assert.False((await iyzico.VerifyCallbackAsync(new Dictionary<string, string?> { ["token"] = "x" }, new Core.Entities.Payment())).Success);
        Assert.False((await iyzico.QueryStatusAsync("conversation")).Success);
        // Dönüş adresi değişmedi: iyzico POST /Reservation/PaymentCallback'e döner.
        var controller = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(),
            "IVA.HotelManagement.Web", "Controllers", "PaymentController.cs"));
        Assert.Contains("/Reservation/PaymentCallback", controller);
    }

    private static readonly IyzicoSettings CurrentIyzico = new()
        { ApiKey = "current-synthetic-key", SecretKey = "current-synthetic-secret", BaseUrl = "https://sandbox-api.iyzipay.com", IsEnabled = true };
    private static readonly string CurrentIyzicoRef = IyzicoPaymentService.AccountRefFor(CurrentIyzico)!;

    private static PaymentServiceFactory Factory(string? selection, out FakeArchive archive, string deployment = "Iyzico")
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<IyzicoSettings>>(Options.Create(CurrentIyzico));
        services.AddSingleton<IyzicoPaymentService>();
        services.AddSingleton<IOptions<NestPaySettings>>(Options.Create(new NestPaySettings()));
        services.AddSingleton(NestPayTests.Catalog());
        services.AddSingleton<INestPayStatusQuery, NestPayStatusQueryUnavailable>();
        services.AddSingleton<NestPayPaymentService>();
        var fake = new FakeArchive();
        services.AddSingleton<IPaymentCredentialArchive>(fake);
        services.AddSingleton<IPaymentProviderSelection>(new FakeSelection(selection));
        archive = fake;
        return new PaymentServiceFactory(services.BuildServiceProvider(), Options.Create(new PaymentSettings { ActiveProvider = deployment }));
    }

    private sealed class FakeSelection(string? value) : IPaymentProviderSelection
    {
        public string? ReadSelectedProvider() => value;
    }

    private sealed class FakeArchive : IPaymentCredentialArchive
    {
        public Dictionary<string, object> Rows { get; } = new();
        public List<(string Provider, string Ref)> Requests { get; } = new();
        public T? ReadArchived<T>(string provider, string accountRef) where T : class
        {
            Requests.Add((provider, accountRef));
            return Rows.GetValueOrDefault(TenantIntegrationStore.ArchiveSection(provider, accountRef)) as T;
        }
    }

    private static async Task<JsonElement> Json(Task<IActionResult> action)
    {
        var json = Assert.IsType<JsonResult>(await action);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(json.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return doc.RootElement.Clone();
    }

    private static (SiteSettingsController Controller, Settings Settings) Create()
    {
        var settings = new Settings();
        var http = new DefaultHttpContext();
        http.Request.Headers.XRequestedWith = "XMLHttpRequest";
        var controller = new SiteSettingsController(settings, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
            TempData = new TempDataDictionary(http, new NoTempData())
        };
        return (controller, settings);
    }

    private sealed class Settings : ISiteSettingService
    {
        public Dictionary<string, string?> Values { get; } = new();
        public Task<string?> GetValueAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task<Dictionary<string, string?>> GetAllAsync() => Task.FromResult(new Dictionary<string, string?>(Values));
        public Task SetValueAsync(string key, string? value) { Values[key] = value; return Task.CompletedTask; }
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
