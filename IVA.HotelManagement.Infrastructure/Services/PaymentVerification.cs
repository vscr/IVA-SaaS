using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Iyzipay.Model;
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Infrastructure.Services;

public static class PaymentVerification
{
    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static bool MatchesToken(string? digest, string? token) =>
        digest?.Length == 64 && !string.IsNullOrWhiteSpace(token) && token.Length <= 2048
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(digest), Encoding.ASCII.GetBytes(HashToken(token)));

    // https://docs.iyzico.com/ek-servisler/imza-yanitinin-dogrulanmasi
    public static bool VerifySignature(string? signature, string secret, params string?[] fields)
    {
        if (signature?.Length != 64 || string.IsNullOrWhiteSpace(secret)) return false;
        try
        {
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(string.Join(":", fields)));
            return CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(signature));
        }
        catch (FormatException) { return false; }
    }

    private static string Money(string value) => decimal.Parse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
        .ToString("0.############################", CultureInfo.InvariantCulture);

    // /payment/detail uses this six-field order, unlike the checkout-token retrieval signature.
    public static PaymentResultDto ReadPayment(Iyzipay.Model.Payment response, string secret)
    {
        var invalid = new PaymentResultDto { ErrorMessage = "Ödeme sonucu güvenli biçimde doğrulanamadı." };
        try
        {
            if (response.Status != "success" || response.PaymentStatus != "SUCCESS" || response.FraudStatus != 1
                || !VerifySignature(response.Signature, secret, response.PaymentId, response.Currency,
                    response.BasketId, response.ConversationId, Money(response.PaidPrice), Money(response.Price))) return invalid;
            return new PaymentResultDto
            {
                Success = true, SignatureVerified = true,
                ProviderTransactionId = response.PaymentId,
                ProviderPaymentTransactionId = response.PaymentItems?.Count == 1 ? response.PaymentItems[0].PaymentTransactionId : null,
                BasketId = response.BasketId, ConversationId = response.ConversationId, Currency = response.Currency,
                BasketAmount = decimal.Parse(response.Price, CultureInfo.InvariantCulture),
                PaidAmount = decimal.Parse(response.PaidPrice, CultureInfo.InvariantCulture)
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentNullException) { return invalid; }
    }

    public static PaymentResultDto ReadCheckout(CheckoutForm response, string token, string secret)
    {
        var invalid = new PaymentResultDto { ErrorMessage = "Ödeme sonucu güvenli biçimde doğrulanamadı." };
        try
        {
            if (response.Status != "success" || response.Token != token
                || !VerifySignature(response.Signature, secret, response.PaymentStatus, response.PaymentId,
                    response.Currency, response.BasketId, response.ConversationId,
                    Money(response.PaidPrice), Money(response.Price), response.Token)) return invalid;
            return new PaymentResultDto
            {
                SignatureVerified = true,
                Success = response.PaymentStatus == "SUCCESS" && response.FraudStatus == 1,
                Token = response.Token, BasketId = response.BasketId, Currency = response.Currency,
                BasketAmount = decimal.Parse(response.Price, CultureInfo.InvariantCulture),
                PaidAmount = decimal.Parse(response.PaidPrice, CultureInfo.InvariantCulture),
                ProviderTransactionId = response.PaymentId,
                ErrorMessage = response.PaymentStatus == "SUCCESS" && response.FraudStatus == 1 ? null : "Ödeme henüz onaylanmadı."
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentNullException) { return invalid; }
    }
}
