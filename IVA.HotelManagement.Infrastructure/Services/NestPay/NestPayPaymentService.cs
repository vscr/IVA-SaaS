using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Infrastructure.Services.NestPay;

/// <summary>Read-only status transport; an unavailable response never approves a payment.</summary>
public interface INestPayStatusQuery
{
    Task<PaymentResultDto> QueryAsync(NestPaySettings settings, Uri api, string orderId);
}

public sealed class NestPayStatusQueryUnavailable : INestPayStatusQuery
{
    public Task<PaymentResultDto> QueryAsync(NestPaySettings settings, Uri api, string orderId) =>
        Task.FromResult(new PaymentResultDto { ErrorMessage = "NestPay durum sorgusu henüz kullanılamıyor; banka panelinden kontrol edin." });
}

public sealed class NestPayPaymentService(IOptions<NestPaySettings> options, NestPayBankCatalog catalog, INestPayStatusQuery statusQuery)
    : IPaymentService
{
    private readonly NestPaySettings settings = options.Value;
    public string ProviderName => PaymentProviders.NestPayName;
    public PaymentCheckoutKind CheckoutKind => PaymentCheckoutKind.RedirectPost;
    public bool HasKeys => HasValidKeys(settings) && catalog.Gateway(settings) != null;
    public bool IsConfigured => settings.IsEnabled && HasKeys && (settings.Environment == "sandbox" || settings.Environment == "live" && HasApiCredentials && catalog.IsVerified(settings));
    public bool HasApiCredentials => !string.IsNullOrWhiteSpace(settings.ApiUser) && !string.IsNullOrWhiteSpace(settings.ApiPassword);
    public string? AccountRef => AccountRefFor(settings);

    public static bool HasValidKeys(NestPaySettings value) =>
        value.Environment is "sandbox" or "live" && value.Bank is { Length: > 0 and <= 32 }
        && value.Bank.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        && value.StoreNo is { Length: > 0 and <= 15 } && value.StoreNo.All(char.IsAsciiLetterOrDigit)
        && value.StoreKey is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(value.StoreKey)
        && value.ApiUser is { Length: <= 256 } && value.ApiPassword is { Length: <= 256 }
        && string.IsNullOrWhiteSpace(value.ApiUser) == string.IsNullOrWhiteSpace(value.ApiPassword);

    // Stable account identity fits both Payments(64) and "NestPay@" credential section(64).
    public static string? AccountRefFor(NestPaySettings value) => HasValidKeys(value)
        ? PaymentProviders.NestPayAccountPrefix + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{value.Bank}|{value.StoreNo}|{value.Environment}")))[..48].ToLowerInvariant() : null;

    public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request)
    {
        if (!IsConfigured) return Task.FromResult(new PaymentInitResultDto { ErrorMessage = "NestPay kurulumu tamamlanmamış." });
        if (request.Currency != "TRY" || request.Amount <= 0 || decimal.Round(request.Amount, 2) != request.Amount)
            return Task.FromResult(new PaymentInitResultDto { ErrorMessage = "NestPay yalnız TRY ve peşin ödemeyi destekliyor." });
        if (request.ConversationId.Length is 0 or > 64 || !Uri.TryCreate(request.CallbackUrl, UriKind.Absolute, out var callback)
            || callback.Scheme is not ("https" or "http"))
            return Task.FromResult(new PaymentInitResultDto { ErrorMessage = "Ödeme dönüş adresi geçersiz." });
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var returnUrl = request.CallbackUrl + (request.CallbackUrl.Contains('?') ? "&" : "?") + "cbt=" + token;
        var fields = new Dictionary<string, string?>
        {
            ["clientid"] = settings.StoreNo,
            ["storetype"] = "3d_pay_hosting",
            ["islemtipi"] = "Auth",
            ["amount"] = request.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            ["currency"] = "949",
            ["oid"] = request.ConversationId,
            ["okUrl"] = returnUrl,
            ["failUrl"] = returnUrl,
            ["rnd"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant(),
            ["lang"] = request.Locale == "tr" ? "tr" : "en",
            ["hashAlgorithm"] = "ver3",
            ["encoding"] = "utf-8"
        };
        fields["hash"] = NestPayHash.Compute(fields, settings.StoreKey);
        return Task.FromResult(new PaymentInitResultDto
        {
            Success = true, Token = token, CheckoutKind = CheckoutKind,
            RedirectUrl = catalog.Gateway(settings)!.AbsoluteUri, RedirectFields = fields
        });
    }

    public Task<PaymentResultDto> VerifyCallbackAsync(IReadOnlyDictionary<string, string?> fields, Payment payment)
    {
        var result = new PaymentResultDto();
        if (!HasKeys || !NestPayHash.Verify(fields, settings.StoreKey)) return Task.FromResult(result);
        // Identity is parsed only after the signature. Do not persist or log raw gateway fields.
        var values = new Dictionary<string, string?>(fields, StringComparer.OrdinalIgnoreCase);
        string? Get(string name) => values.GetValueOrDefault(name);
        result.SignatureVerified = true;
        result.ConversationId = result.BasketId = Get("oid");
        result.Currency = Get("currency") == "949" ? "TRY" : Get("currency");
        if (decimal.TryParse(Get("amount"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            result.BasketAmount = result.PaidAmount = amount;
        var transaction = Get("TransId");
        // A signed response for another order/merchant must not claim that order's transaction id.
        result.ProviderTransactionId = Get("oid") == payment.ConversationId && Get("clientid") == settings.StoreNo
            && transaction?.Length is > 0 and <= 100 ? transaction : null;
        result.RawResponse = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["ProcReturnCode"] = SafeCode(Get("ProcReturnCode")),
            ["mdStatus"] = SafeCode(Get("mdStatus")),
            ["TransId"] = result.ProviderTransactionId,
            ["AuthCode"] = SafeCode(Get("AuthCode"))
        });
        var matchesPayment = result.ConversationId == payment.ConversationId && result.Currency == payment.Currency
            && result.BasketAmount == payment.Amount && result.PaidAmount == payment.Amount
            && Get("clientid") == settings.StoreNo && Get("hashAlgorithm") == "ver3"
            && result.ProviderTransactionId != null;
        result.Success = NestPayCallbackClassification.Classify(values, matchesPayment) == NestPayCallbackOutcome.Success;
        if (!result.Success) result.ErrorMessage = "Banka sonucu onaylanmadı veya ödeme kaydıyla eşleşmedi; kontrol gerekli.";
        return Task.FromResult(result);
    }

    private static string? SafeCode(string? value) =>
        value is { Length: <= 16 } && value.All(char.IsAsciiLetterOrDigit) ? value : null;

    public Task<PaymentResultDto> QueryStatusAsync(string orderId) =>
        HasKeys && HasApiCredentials && catalog.Api(settings) is { } api && orderId.Length is > 0 and <= 64
            ? statusQuery.QueryAsync(settings, api, orderId)
            : Task.FromResult(new PaymentResultDto { ErrorMessage = "NestPay durum sorgusu için API kullanıcısı ve banka API adresi gerekir." });

    public Task<PaymentResultDto> VerifyAsync(string token) =>
        Task.FromResult(new PaymentResultDto { ErrorMessage = "NestPay imzalı form dönüşü gerekir." });
    public bool RequiresManualRefund => !HasApiCredentials;
    public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request) => Refund(request, false);
    public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => Refund(request, true);
    private Task<PaymentRefundResultDto> Refund(PaymentRefundRequestDto request, bool cancel) =>
        RequiresManualRefund ? Task.FromResult(new PaymentRefundResultDto {
            OutcomeUnknown = true, Amount = request.Amount, ProviderReference = "manual", ErrorMessage = NestPayApiClient.ManualMessage
        }) : statusQuery is INestPayRefundApi api ? api.RefundAsync(settings, request, cancel)
            : Task.FromResult(new PaymentRefundResultDto { ErrorMessage = "Banka iade hizmeti kullanılamıyor; işlem gönderilmedi." });
}
