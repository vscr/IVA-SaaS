using System.Globalization;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Infrastructure.Services.NestPay;

public interface INestPayRefundApi
{
    Task<PaymentRefundResultDto> RefundAsync(NestPaySettings settings, PaymentRefundRequestDto request, bool cancel);
}

public enum NestPayRefundOutcome { Success, Failed, Unknown }

public static class NestPayRefundClassification
{
    // Unlike a checkout rejection, a missing refund response may follow a completed money movement.
    public static NestPayRefundOutcome Classify(string? response, string? code, string? transaction) =>
        response is "Declined" or "Error" ? NestPayRefundOutcome.Failed :
        response == "Approved" && code == "00" && NestPayApiClient.SafeTransaction(transaction) != null
            ? NestPayRefundOutcome.Success : NestPayRefundOutcome.Unknown;
}

/// <summary>CC5 XML transport. Protocol sources and bank-specific confirmations: docs/NESTPAY_PC.md.</summary>
public sealed class NestPayApiClient(IHttpClientFactory clients, NestPayBankCatalog catalog) : INestPayStatusQuery, INestPayRefundApi
{
    static NestPayApiClient() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    public const string ClientName = "NestPayApi";
    public const int MaxResponseBytes = 65536;
    public const string ManualMessage = "Bu iadeyi bankanızın üye işyeri panelinden yapın, sonra burada 'iade yapıldı' diye işaretleyin.";
    private sealed record Reply(XElement? Xml, string? Failure);
    internal static string? SafeTransaction(string? value) => value is { Length: > 0 and <= 64 }
        && !value.Equals("manual", StringComparison.OrdinalIgnoreCase) // Reserved local decision marker, never a gateway reference.
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? value : null;
    private static string? Field(XElement? xml, string name) => xml?.Elements(name).SingleOrDefault()?.Value;
    private static string? Code(string? value) => value is { Length: 2 } && value.All(char.IsAsciiLetterOrDigit) ? value : null;
    private static string SafeResponse(string? value) => value is "Approved" or "Declined" or "Error" ? value : "";
    private static string SafeRaw(XElement? xml, string? failure = null) => JsonSerializer.Serialize(new
    {
        Response = SafeResponse(Field(xml, "Response")), ProcReturnCode = Code(Field(xml, "ProcReturnCode")),
        TransId = SafeTransaction(Field(xml, "TransId")), ErrorCode = failure
    });

    private static XElement Request(NestPaySettings settings, string order) => new("CC5Request",
        new XElement("Name", settings.ApiUser), new XElement("Password", settings.ApiPassword),
        new XElement("ClientId", settings.StoreNo), new XElement("OrderId", order));

    private async Task<Reply> SendAsync(NestPaySettings settings, XElement xml)
    {
        var endpoint = catalog.Api(settings);
        if (endpoint == null) return new(null, "configuration");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            // data=XML_DATA is documented. Bank-specific form Content-Type/UTF-8 acceptance: TEYIT EDILECEK.
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["data"] = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + xml.ToString(SaveOptions.DisableFormatting)
                })
            };
            using var response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode) return new(null, "http");
            if (response.Content.Headers.ContentLength > MaxResponseBytes) return new(null, "oversize");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var bytes = new byte[4096];
            int count;
            while ((count = await input.ReadAsync(bytes, timeout.Token)) > 0)
            {
                if (buffer.Length + count > MaxResponseBytes) return new(null, "oversize");
                buffer.Write(bytes, 0, count);
            }
            if (buffer.Length == 0) return new(null, "empty");
            buffer.Position = 0;
            using var reader = XmlReader.Create(buffer, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxResponseBytes
            });
            var root = XDocument.Load(reader).Root;
            if (root?.Name != "CC5Response" || root.DescendantsAndSelf().Any(e => e.Name.Namespace != XNamespace.None)
                || root.Elements().Any(e => e.Name != "Extra" && e.HasElements)
                || root.Element("Extra")?.Elements().Any(e => e.HasElements) == true
                || root.Elements().GroupBy(e => e.Name).Any(g => g.Count() != 1)
                || root.Element("Extra")?.Elements().GroupBy(e => e.Name).Any(g => g.Count() != 1) == true)
                return new(null, "invalidxml");
            return new(root, null);
        }
        catch (OperationCanceledException) { return new(null, "timeout"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or XmlException or InvalidOperationException)
        { return new(null, "unreadable"); } // Never log exception bodies, raw XML or credentials.
    }

    public async Task<PaymentRefundResultDto> RefundAsync(NestPaySettings settings, PaymentRefundRequestDto request, bool cancel)
    {
        if (!NestPayPaymentService.HasValidKeys(settings) || string.IsNullOrWhiteSpace(settings.ApiUser)
            || string.IsNullOrWhiteSpace(settings.ApiPassword) || catalog.Api(settings) == null
            || request.Currency != "TRY" || request.Amount <= 0 || decimal.Round(request.Amount, 2) != request.Amount
            || request.ProviderOrderId is not { Length: > 0 and <= 64 } || SafeTransaction(request.ProviderPaymentId) == null)
            return new() { ErrorMessage = "Banka iade bilgileri eksik veya geçersiz; işlem gönderilmedi." };
        var xml = Request(settings, request.ProviderOrderId);
        xml.Add(new XElement("Type", cancel ? "Void" : "Credit"),
            new XElement("Total", request.Amount.ToString("0.00", CultureInfo.InvariantCulture)),
            new XElement("Currency", "949"), new XElement("TransId", request.ProviderPaymentId));
        var reply = await SendAsync(settings, xml);
        var outcome = reply.Failure != null ? NestPayRefundOutcome.Unknown :
            NestPayRefundClassification.Classify(Field(reply.Xml, "Response"), Field(reply.Xml, "ProcReturnCode"), Field(reply.Xml, "TransId"));
        // A contradictory order identity cannot confirm a financial result.
        if (outcome == NestPayRefundOutcome.Success && Field(reply.Xml, "OrderId") != request.ProviderOrderId)
            outcome = NestPayRefundOutcome.Unknown;
        return new()
        {
            Success = outcome == NestPayRefundOutcome.Success, OutcomeUnknown = outcome == NestPayRefundOutcome.Unknown,
            Amount = request.Amount, Currency = "TRY", ProviderPaymentId = request.ProviderPaymentId,
            ProviderReference = SafeTransaction(Field(reply.Xml, "TransId")), RawResponse = SafeRaw(reply.Xml, reply.Failure),
            ErrorMessage = outcome == NestPayRefundOutcome.Success ? null : outcome == NestPayRefundOutcome.Unknown
                ? "Banka iadesinin sonucu bilinmiyor; banka panelinden kontrol edin."
                : cancel ? VoidError(reply.Xml)
                : "Banka iadeyi reddetti. Banka panelinden kontrol ederek yeniden deneyin."
        };
    }

    private static string VoidError(XElement? xml)
    {
        // Bank-specific settlement error code is TEYIT EDILECEK; never persist or echo ErrMsg.
        var message = Field(xml, "ErrMsg") ?? "";
        return message.Contains("batch closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("settled", StringComparison.OrdinalIgnoreCase)
            || message.Contains("gün sonu", StringComparison.OrdinalIgnoreCase)
            ? "Gün sonu geçtiği için iptal edilemedi; iade (tam tutar) kullanın."
            : "Banka iptali reddetti. Banka panelinden kontrol ederek yeniden deneyin.";
    }

    public async Task<PaymentResultDto> QueryAsync(NestPaySettings settings, Uri api, string orderId)
    {
        // Ignore a caller-provided URI: only the deployment-owned catalog can select the recipient.
        if (!NestPayPaymentService.HasValidKeys(settings) || string.IsNullOrWhiteSpace(settings.ApiUser)
            || string.IsNullOrWhiteSpace(settings.ApiPassword) || catalog.Api(settings) == null || orderId.Length is 0 or > 64)
            return new() { ErrorMessage = "Banka durum sorgusu bilgileri eksik." };
        var xml = Request(settings, orderId);
        xml.Add(new XElement("Extra", new XElement("ORDERSTATUS", "QUERY")));
        var reply = await SendAsync(settings, xml);
        var root = reply.Xml; var extra = root?.Element("Extra");
        // Separate Extra tags are documented. Packed ORDERSTATUS text is deliberately not guessed.
        var transaction = SafeTransaction(Field(root, "TransId"));
        var minor = Field(extra, "CAPTURE_AMT");
        var original = Field(extra, "ORIG_TRANS_AMT");
        // Bank-specific currency response field (Currency / Extra.CURRENCY): TEYIT EDILECEK.
        // Absence never implies TRY; it leaves the payment in review until the bank profile is confirmed.
        var currency = Field(root, "Currency") ?? Field(extra, "CURRENCY");
        var valid = reply.Failure == null && Field(root, "Response") == "Approved" && Field(root, "ProcReturnCode") == "00"
            && Field(root, "OrderId") == orderId && Field(extra, "ORD_ID") == orderId
            && transaction != null && Field(extra, "TRANS_ID") == transaction
            && Field(extra, "CHARGE_TYPE_CD") == "S" && Field(extra, "TRANS_STAT") is "C" or "S"
            && Field(extra, "PROC_RET_CD") == "00" && currency == "949"
            && (Field(root, "Currency") == null || Field(extra, "CURRENCY") == null || Field(root, "Currency") == Field(extra, "CURRENCY"))
            && minor is { Length: > 0 and <= 16 } && minor.All(char.IsAsciiDigit)
            && original is { Length: > 0 and <= 16 } && original.All(char.IsAsciiDigit);
        decimal captured = 0, authorized = 0;
        valid = valid && decimal.TryParse(minor, NumberStyles.None, CultureInfo.InvariantCulture, out captured)
            && decimal.TryParse(original, NumberStyles.None, CultureInfo.InvariantCulture, out authorized)
            && captured > 0 && captured == authorized;
        return new()
        {
            Success = valid, SignatureVerified = valid, ConversationId = orderId, BasketId = orderId,
            Currency = currency == "949" ? "TRY" : currency, BasketAmount = captured / 100m, PaidAmount = captured / 100m,
            ProviderTransactionId = transaction, RawResponse = SafeRaw(root, reply.Failure),
            ErrorMessage = valid ? null : "Banka siparişi ödenmiş olarak doğrulamadı; inceleme gerekli."
        };
    }
}
