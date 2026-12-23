using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class NestPayTests
{
    internal static NestPaySettings Settings(string merchant = "SYNTH001") => new()
        { Bank = "isbank", Environment = "sandbox", StoreNo = merchant, StoreKey = @"synthetic\|store-key", IsEnabled = true };
    internal static NestPayBankCatalog Catalog() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["NestPay:Banks:isbank:Name"] = "İş Bankası",
        ["NestPay:Banks:isbank:TestGateway"] = "https://bank.example.test/3d",
        ["NestPay:Banks:isbank:TestApi"] = "https://bank.example.test/api"
    }).Build());
    internal static NestPayPaymentService Provider(NestPaySettings? settings = null, INestPayStatusQuery? query = null) =>
        new(Options.Create(settings ?? Settings()), Catalog(), query ?? new NestPayStatusQueryUnavailable());
    internal static Dictionary<string, string?> Callback(string order = "order-1", string transaction = "tx-1", NestPaySettings? settings = null)
    {
        settings ??= Settings();
        var fields = new Dictionary<string, string?>
        {
            ["clientid"] = settings.StoreNo, ["oid"] = order, ["amount"] = "95.93", ["currency"] = "949",
            ["hashAlgorithm"] = "ver3", ["Response"] = "Approved", ["ProcReturnCode"] = "00", ["mdStatus"] = "1",
            ["TransId"] = transaction, ["AuthCode"] = "S12345", ["maskedPan"] = "synthetic-sensitive-card-label",
            ["cardHolderName"] = "synthetic-sensitive-name", ["encoding"] = "utf-8", ["countdown"] = "5"
        };
        Sign(fields, settings);
        return fields;
    }
    internal static void Sign(Dictionary<string, string?> fields, NestPaySettings? settings = null) =>
        fields["HASH"] = NestPayHash.Compute(fields, (settings ?? Settings()).StoreKey, response: true);
    private static Payment Payment() => new() { ConversationId = "order-1", Amount = 95.93m, Currency = "TRY" };

    [Fact]
    public void DocumentationEscapingExampleHasAnIndependentSha512Vector()
    {
        // Payten "Hash Version 3", v2.1 (06.02.2024), §2.1, public document copy:
        // https://de.scribd.com/document/775133608/Hash-Ver3-Dokumantasyon-2024-TR
        // Published example is not an operational merchant credential. Expected digest: Python hashlib.
        const string original = @"ORDER-256712jbs\j6b|";
        Assert.Equal(@"ORDER-256712jbs\\j6b\|", NestPayHash.Escape(original));
        Assert.Equal("x2pqDqbKXZjeKlhPhy7mc9tuqH3ezy2JhvtGRnP2Fjp6pVifBlLp69u75KibAwI1CCr8o025TI/m/DDctwpLIA==", NestPayHash.Compute(new Dictionary<string, string?> { ["oid"] = original }, "TEST1234"));
    }

    [Fact]
    public void DocumentationParameterOrderAndEmptyInstalmentHaveAnIndependentVector()
    {
        // §2.1 example parameters, with synthetic .example.test URLs replacing the document's merchant URLs.
        var fields = new Dictionary<string, string?>
        {
            ["clientId"] = "100200127", ["amount"] = "95.93", ["okurl"] = "https://merchant.example.test/ok",
            ["failUrl"] = "https://merchant.example.test/fail", ["TranType"] = "Auth", ["Instalment"] = "",
            ["callbackUrl"] = "https://merchant.example.test/callback", ["currency"] = "949", ["rnd"] = "87954458746",
            ["storeType"] = "3D", ["lang"] = "tr", ["hashAlgorithm"] = "ver3",
            ["BillToName"] = "name", ["BillTocompany"] = "billToCompany", ["refreshTime"] = "5"
        };
        Assert.Equal("JfBtJFmVhNLgArsWpdcQbq2LuNSAqRZgeLD2JYMy06o2P8PtoxrPdbQBCp7KiqGGHx/2BMztxr8/wOx9hZSZqA==", NestPayHash.Compute(fields, "TEST1234"));
    }

    [Fact]
    public void HashEscapesKeyAndValuesAndRejectsDuplicateNamesTamperingAndBadBase64()
    {
        var fields = new Dictionary<string, string?> { ["b"] = "", ["A"] = @"a\b|c", ["encoding"] = "ignored", ["hash"] = "ignored" };
        Assert.Equal("i+mFJs+GlmWKN0UN5LuV06H4Rofk1RDbO5QyZpUf3hx4vUrzc0wdgI/CyvFF1hCGv0RKfsj6GCr025iU8v7GJQ==", NestPayHash.Compute(fields, @"k\|"));
        fields["hash"] = NestPayHash.Compute(fields, @"k\|");
        Assert.True(NestPayHash.Verify(fields, @"k\|"));
        fields["countdown"] = "60"; // excluded only in bank responses (§2.2)
        Assert.True(NestPayHash.Verify(fields, @"k\|"));
        Assert.NotEqual(fields["hash"], NestPayHash.Compute(fields, @"k\|"));
        fields["A"] += "x";
        Assert.False(NestPayHash.Verify(fields, @"k\|"));
        fields["hash"] = new string('?', 88);
        Assert.False(NestPayHash.Verify(fields, @"k\|"));
        fields["a"] = "duplicate";
        Assert.False(NestPayHash.Verify(fields, @"k\|"));
        Assert.Throws<ArgumentException>(() => NestPayHash.Compute(fields, @"k\|"));
    }

    [Fact]
    public async Task HostingSendsOnlyMinimalSignedFieldsAndRandomReturnBinding()
    {
        var request = new PaymentRequestDto { ConversationId = "order-1", Amount = 95.93m, Currency = "TRY",
            CallbackUrl = "https://hotel.example.test/Payment/Callback/NestPay?cid=order-1&lang=ar",
            BuyerEmail = "private@example.test", BuyerName = "Private", Locale = "en" };
        IPaymentService provider = Provider();
        var result = await provider.InitializeAsync(request);
        var second = await provider.InitializeAsync(request);
        Assert.True(result.Success);
        Assert.Equal(PaymentCheckoutKind.RedirectPost, result.CheckoutKind);
        Assert.Equal("https://bank.example.test/3d", result.RedirectUrl);
        Assert.NotEqual(result.Token, second.Token);
        Assert.Equal(64, result.Token!.Length);
        var fields = result.RedirectFields!;
        Assert.Equal("3d_pay_hosting", fields["storetype"]);
        Assert.Equal("Auth", fields["islemtipi"]);
        Assert.Equal("95.93", fields["amount"]); Assert.Equal("949", fields["currency"]);
        Assert.Equal(fields["okUrl"], fields["failUrl"]); Assert.Contains("&cbt=" + result.Token, fields["okUrl"]);
        Assert.DoesNotContain("private@example.test", string.Join("", fields.Values));
        Assert.DoesNotContain(Settings().StoreKey, fields.Values);
        Assert.DoesNotContain("pan", fields.Keys); Assert.DoesNotContain("instalment", fields.Keys);
        Assert.True(NestPayHash.Verify(fields, Settings().StoreKey));
        request.Currency = "EUR";
        Assert.False((await provider.InitializeAsync(request)).Success);
        request.Currency = "TRY"; request.Amount = 1.234m;
        Assert.False((await provider.InitializeAsync(request)).Success);
    }

    [Theory]
    [InlineData("Response", "Declined")]
    [InlineData("ProcReturnCode", "05")]
    [InlineData("mdStatus", "2")]
    [InlineData("mdStatus", "3")]
    [InlineData("mdStatus", "4")]
    [InlineData("mdStatus", "")]
    [InlineData("oid", "another-order")]
    [InlineData("amount", "95.94")]
    [InlineData("amount", "95,93")]
    [InlineData("currency", "978")]
    [InlineData("clientid", "OTHER001")]
    [InlineData("TransId", "")]
    [InlineData("hashAlgorithm", "ver2")]
    public async Task SignedButUnacceptableResponsesCannotApprove(string field, string? value)
    {
        var fields = Callback(); fields[field] = value; Sign(fields);
        var result = await Provider().VerifyCallbackAsync(fields, Payment());
        Assert.True(result.SignatureVerified); Assert.False(result.Success);
    }

    [Fact]
    public async Task ApprovedResponseIsSanitizedAndTamperedSignatureHasNoParsedData()
    {
        var fields = Callback();
        var result = await Provider().VerifyCallbackAsync(fields, Payment());
        Assert.True(result.SignatureVerified); Assert.True(result.Success);
        Assert.Equal(95.93m, result.PaidAmount);
        Assert.Equal("tx-1", result.ProviderTransactionId);
        Assert.DoesNotContain("sensitive", result.RawResponse);
        Assert.DoesNotContain("HASH", result.RawResponse);
        fields["amount"] = "100.00";
        var tampered = await Provider().VerifyCallbackAsync(fields, Payment());
        Assert.False(tampered.SignatureVerified); Assert.Null(tampered.RawResponse); Assert.Null(tampered.ProviderTransactionId);
    }

    [Fact]
    public async Task AccountAndCatalogFailClosedAndDisabledAccountsStillVerifyOldCallbacks()
    {
        var current = Settings(); var reference = NestPayPaymentService.AccountRefFor(current);
        Assert.StartsWith("np:", reference); Assert.True(("NestPay@" + reference).Length <= 64);
        Assert.DoesNotContain(current.StoreNo, reference);
        var changed = Settings("SYNTH002");
        Assert.NotEqual(reference, NestPayPaymentService.AccountRefFor(changed));
        changed = Settings(); changed.Environment = "live";
        Assert.NotEqual(reference, NestPayPaymentService.AccountRefFor(changed));
        current.IsEnabled = false;
        Assert.False(Provider(current).IsConfigured);
        Assert.True((await Provider(current).VerifyCallbackAsync(Callback(), Payment())).Success);
        current.Bank = "https://attacker.example.test";
        Assert.False(Provider(current).HasKeys);
        Assert.Null(Catalog().Gateway(current));
        Assert.False((await Provider().QueryStatusAsync("order-1")).Success);
        Assert.False((await Provider().RefundAsync(new())).Success);
        Assert.False((await Provider().CancelAsync(new())).Success);
    }
    [Fact]
    public async Task MalformedCredentialsAndLiveCheckoutFailClosed()
    {
        foreach (var field in new[] { "Bank", "StoreNo", "StoreKey", "ApiUser", "ApiPassword" })
        {
            var malformed = Settings();
            typeof(NestPaySettings).GetProperty(field)!.SetValue(malformed, null);
            Assert.False(Provider(malformed).IsConfigured);
            Assert.False((await Provider(malformed).VerifyCallbackAsync(Callback(), Payment())).SignatureVerified);
        }
        var partial = Settings(); partial.ApiUser = "synthetic-user";
        Assert.False(Provider(partial).IsConfigured);
        var live = Settings(); live.Environment = "live"; live.ApiUser = "synthetic-user"; live.ApiPassword = "synthetic-password";
        var catalog = new NestPayBankCatalog(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["NestPay:Banks:isbank:LiveGateway"] = "https://bank.example.test/3d",
            ["NestPay:Banks:isbank:LiveApi"] = "https://bank.example.test/api"
        }).Build());
        IPaymentService provider = new NestPayPaymentService(Options.Create(live), catalog, new NestPayStatusQueryUnavailable());
        Assert.False(provider.IsConfigured);
        Assert.False((await provider.InitializeAsync(new())).Success);
    }

    [Theory]
    [InlineData("oid", "another-order")]
    [InlineData("clientid", "OTHER001")]
    public async Task SignedForeignIdentityCannotClaimAnotherPaymentsTransaction(string field, string value)
    {
        var fields = Callback(); fields[field] = value; Sign(fields);
        var result = await Provider().VerifyCallbackAsync(fields, Payment());
        Assert.True(result.SignatureVerified); Assert.False(result.Success);
        Assert.Null(result.ProviderTransactionId);
    }

    [Theory]
    [InlineData("Approved", "00", "1", null, null, true, NestPayCallbackOutcome.Success)]
    [InlineData("Approved", "00", "2", null, null, true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "3", null, null, true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "4", null, null, true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "05", "1", null, null, true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "1", "amount", "95.94", true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "1", "currency", "978", true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "1", "oid", "another-order", true, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Approved", "00", "1", null, null, false, NestPayCallbackOutcome.ReviewRequired)]
    [InlineData("Declined", "05", "1", null, null, true, NestPayCallbackOutcome.Failed)]
    [InlineData("Declined", "00", "1", null, null, true, NestPayCallbackOutcome.Failed)]
    [InlineData("Error", "99", "1", null, null, true, NestPayCallbackOutcome.Failed)]
    [InlineData(null, "00", "1", null, null, true, NestPayCallbackOutcome.Failed)]
    [InlineData("", "00", "1", null, null, true, NestPayCallbackOutcome.Failed)]
    public async Task SignedCallbackClassificationSeparatesDefiniteRejectionFromPossibleCharge(
        string? response, string code, string mdStatus, string? mismatchField, string? mismatchValue,
        bool apiConfirmed, NestPayCallbackOutcome expected)
    {
        var fields = Callback();
        if (response == null) fields.Remove("Response"); else fields["Response"] = response;
        fields["ProcReturnCode"] = code; fields["mdStatus"] = mdStatus;
        if (mismatchField != null) fields[mismatchField] = mismatchValue;
        Sign(fields);
        var result = await Provider().VerifyCallbackAsync(fields, Payment());
        Assert.True(result.SignatureVerified);
        Assert.Equal(NestPayCallbackOutcome.Success == expected || !apiConfirmed, result.Success);
        Assert.Equal(expected, NestPayCallbackClassification.Classify(fields, result.Success && apiConfirmed));
        // Field names are case insensitive; values still require the exact bank approval.
        var lower = fields.ToDictionary(f => f.Key.ToLowerInvariant(), f => f.Value);
        Assert.Equal(expected, NestPayCallbackClassification.Classify(lower, result.Success && apiConfirmed));
    }

}
