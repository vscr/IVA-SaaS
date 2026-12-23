using Iyzipay;
using Iyzipay.Model;
using Iyzipay.Request;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using IyzicoOptions = Iyzipay.Options;

namespace IVA.HotelManagement.Infrastructure.Services;

public class IyzicoPaymentService : IPaymentService
{
    private readonly IyzicoSettings _settings;

    public IyzicoPaymentService(IOptions<IyzicoSettings> settings)
    {
        _settings = settings.Value;
    }

    public string ProviderName => "Iyzico";

    public bool IsConfigured => ValidateSettings() == null;

    public string? AccountRef => AccountRefFor(_settings);

    public static string? AccountRefFor(IyzicoSettings settings) => string.IsNullOrWhiteSpace(settings.ApiKey) ? null
        : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(settings.ApiKey + "\n" + settings.BaseUrl)))[..32];

    private IyzicoOptions GetOptions() => new IyzicoOptions
    {
        ApiKey = _settings.ApiKey,
        SecretKey = _settings.SecretKey,
        BaseUrl = _settings.BaseUrl
    };

    private string? ValidateSettings()
    {
        if (!_settings.IsEnabled)
            return "Iyzico entegrasyonu aktif değil. Iyzico:IsEnabled ayarı true olmalı.";

        return ValidateCredentials();
    }

    // Kapatma yalnız yeni ödemeyi durdurur: sürmekte olan 3D dönüşü, mutabakat ve iade alınmış paranın işlemidir.
    private string? ValidateCredentials()
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey)
            || string.IsNullOrWhiteSpace(_settings.SecretKey)
            || _settings.ApiKey.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase)
            || _settings.SecretKey.StartsWith("CHANGE_ME", StringComparison.OrdinalIgnoreCase))
            return "Iyzico API bilgileri bulunamadı. ApiKey ve SecretKey ayarlarını kontrol edin.";

        if (string.IsNullOrWhiteSpace(_settings.BaseUrl))
            return "Iyzico BaseUrl ayarı bulunamadı.";

        return null;
    }

    private static string FormatAmount(decimal amount) =>
        amount.ToString("F2", CultureInfo.InvariantCulture);

    private static string? GetStringProperty(object value, string propertyName)
    {
        var property = value.GetType().GetProperty(propertyName);
        var propertyValue = property?.GetValue(value);
        return propertyValue?.ToString();
    }

    private static decimal GetDecimalProperty(object value, string propertyName)
    {
        var text = GetStringProperty(value, propertyName);
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }

    private static string SafeSerialize(object value)
    {
        try
        {
            return JsonSerializer.Serialize(value, new JsonSerializerOptions
            {
                ReferenceHandler = ReferenceHandler.IgnoreCycles
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                Type = value.GetType().FullName,
                SerializationError = ex.GetBaseException().Message
            });
        }
    }

    private static PaymentRefundResultDto MapRefundResponse(
        object response,
        PaymentRefundRequestDto request,
        string fallbackErrorMessage)
    {
        // iyzico "success" ya da "failure" döndürür. Başka bir değer (boş/okunamayan yanıt) kesin ret değildir: iade
        // yapılmış olabilir → sonucu bilinmiyor (Heritage RefundOutcome).
        var status = GetStringProperty(response, "Status");
        var isSuccess = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
        var isFailure = string.Equals(status, "failure", StringComparison.OrdinalIgnoreCase);
        var rawResponse = SafeSerialize(response);
        var amount = GetDecimalProperty(response, "Price");

        return new PaymentRefundResultDto
        {
            Success = isSuccess,
            OutcomeUnknown = !isSuccess && !isFailure,
            PaymentId = request.PaymentId,
            Type = request.Type,
            Status = isSuccess ? "Success" : "Failed",
            ProviderPaymentId = GetStringProperty(response, "PaymentId") ?? request.ProviderPaymentId,
            ProviderPaymentTransactionId = GetStringProperty(response, "PaymentTransactionId") ?? request.ProviderPaymentTransactionId,
            ProviderReference = GetStringProperty(response, "HostReference")
                ?? GetStringProperty(response, "AuthCode")
                ?? GetStringProperty(response, "SystemTime"),
            Amount = amount > 0 ? amount : request.Amount,
            Currency = request.Currency,
            ErrorMessage = isSuccess ? null : isFailure
                ? GetStringProperty(response, "ErrorMessage") ?? fallbackErrorMessage
                : "iyzico yanıtı okunamadı; iadenin sonucu bilinmiyor. iyzico panelinden kontrol edin.",
            RawResponse = rawResponse
        };
    }

    public async Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request)
    {
        if (request.Currency is not ("TRY" or "USD" or "EUR"))
            return new PaymentInitResultDto { ErrorMessage = "Seçilen para birimi desteklenmiyor." };
        var settingsError = ValidateSettings();
        if (settingsError != null)
        {
            return new PaymentInitResultDto
            {
                Success = false,
                ErrorMessage = settingsError
            };
        }

        var checkoutRequest = new CreateCheckoutFormInitializeRequest
        {
            Locale = request.Locale == "en" ? Locale.EN.ToString() : Locale.TR.ToString(),
            ConversationId = request.ConversationId,
            Price = FormatAmount(request.Amount),
            PaidPrice = FormatAmount(request.Amount),
            Currency = request.Currency,
            BasketId = request.ConversationId,
            PaymentGroup = PaymentGroup.PRODUCT.ToString(),
            CallbackUrl = request.CallbackUrl,
            EnabledInstallments = new List<int> { 1, 2, 3, 6, 9 }
        };

        checkoutRequest.Buyer = new Buyer
        {
            Id = $"BUYER-{request.ReservationId}",
            Name = request.BuyerName,
            Surname = request.BuyerSurname,
            GsmNumber = request.BuyerPhone,
            Email = request.BuyerEmail,
            IdentityNumber = "11111111111", // Yabancı misafirler için varsayılan
            RegistrationAddress = request.BuyerAddress,
            Ip = request.IpAddress,
            City = request.BuyerCity,
            Country = "Turkey"
        };

        checkoutRequest.ShippingAddress = new Address
        {
            ContactName = $"{request.BuyerName} {request.BuyerSurname}",
            City = request.BuyerCity,
            Country = "Turkey",
            Description = request.BuyerAddress
        };

        checkoutRequest.BillingAddress = new Address
        {
            ContactName = $"{request.BuyerName} {request.BuyerSurname}",
            City = request.BuyerCity,
            Country = "Turkey",
            Description = request.BuyerAddress
        };

        var basketItem = new BasketItem
        {
            Id = $"ROOM-{request.ReservationId}",
            Name = request.ItemName,
            Category1 = "Accommodation",
            ItemType = BasketItemType.VIRTUAL.ToString(),
            Price = FormatAmount(request.Amount)
        };

        checkoutRequest.BasketItems = new List<BasketItem> { basketItem };

        var result = await Task.Run(() =>
            CheckoutFormInitialize.Create(checkoutRequest, GetOptions()));

        if (result.Status == "success")
        {
            if (string.IsNullOrWhiteSpace(result.Token) || result.ConversationId != request.ConversationId
                || !PaymentVerification.VerifySignature(result.Signature, _settings.SecretKey, result.ConversationId, result.Token))
                return new PaymentInitResultDto { ErrorMessage = "Ödeme başlatma yanıtının imzası doğrulanamadı." };
            return new PaymentInitResultDto
            {
                Success = true,
                CheckoutFormContent = result.CheckoutFormContent,
                Token = result.Token
            };
        }

        return new PaymentInitResultDto
        {
            Success = false,
            ErrorMessage = result.ErrorMessage ?? "Ödeme başlatılamadı."
        };
    }

    public async Task<PaymentResultDto> VerifyAsync(string token)
    {
        var settingsError = ValidateCredentials();
        if (settingsError != null)
        {
            return new PaymentResultDto
            {
                Success = false,
                ErrorMessage = settingsError
            };
        }

        var request = new RetrieveCheckoutFormRequest
        {
            Locale = Locale.TR.ToString(),
            Token = token
        };

        var result = await Task.Run(() =>
            CheckoutForm.Retrieve(request, GetOptions()));

        return PaymentVerification.ReadCheckout(result, token, _settings.SecretKey);
    }

    public async Task<PaymentResultDto> VerifyByPaymentIdAsync(string paymentId, string conversationId)
    {
        if (ValidateCredentials() is { } error) return new() { ErrorMessage = error };
        if (string.IsNullOrWhiteSpace(paymentId) || paymentId.Length > 100
            || string.IsNullOrWhiteSpace(conversationId) || conversationId.Length > 100)
            return new() { ErrorMessage = "Geçersiz ödeme sorgusu." };
        var request = new RetrievePaymentRequest { Locale = Locale.TR.ToString(), PaymentId = paymentId, ConversationId = conversationId };
        var response = await Task.Run(() => Iyzipay.Model.Payment.Retrieve(request, GetOptions()));
        return PaymentVerification.ReadPayment(response, _settings.SecretKey);
    }

    public async Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request)
    {
        var settingsError = ValidateCredentials();
        if (settingsError != null)
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Refund",
                Amount = request.Amount,
                Currency = request.Currency,
                ErrorMessage = settingsError
            };
        }

        if (string.IsNullOrWhiteSpace(request.ProviderPaymentId))
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Refund",
                Amount = request.Amount,
                Currency = request.Currency,
                ErrorMessage = "İade için iyzico paymentId bulunamadı."
            };
        }

        var refundRequest = new CreateAmountBasedRefundRequest
        {
            Locale = Locale.TR.ToString(),
            ConversationId = request.ConversationId,
            PaymentId = request.ProviderPaymentId,
            Price = FormatAmount(request.Amount),
            Ip = request.IpAddress
        };

        request.Type = "Refund";

        try
        {
            var result = await Task.Run(() =>
                Refund.CreateAmountBasedRefundRequest(refundRequest, GetOptions()));

            return MapRefundResponse(result, request, "İade işlemi başarısız oldu.");
        }
        catch (Exception ex)
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Refund",
                Amount = request.Amount,
                Currency = request.Currency,
                // SDK istisnası (ağ/zaman aşımı) istek gönderildikten sonra da oluşabilir: kesin ret değil.
                OutcomeUnknown = true,
                ErrorMessage = $"iyzico'ya ulaşılamadı; iadenin sonucu bilinmiyor ({ex.GetBaseException().Message}). iyzico panelinden kontrol edin.",
                RawResponse = SafeSerialize(new
                {
                    Exception = ex.GetType().FullName,
                    Message = ex.GetBaseException().Message
                })
            };
        }
    }

    public async Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request)
    {
        var settingsError = ValidateCredentials();
        if (settingsError != null)
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Cancel",
                Amount = request.Amount,
                Currency = request.Currency,
                ErrorMessage = settingsError
            };
        }

        if (string.IsNullOrWhiteSpace(request.ProviderPaymentId))
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Cancel",
                Amount = request.Amount,
                Currency = request.Currency,
                ErrorMessage = "İptal için iyzico paymentId bulunamadı."
            };
        }

        var cancelRequest = new CreateCancelRequest
        {
            Locale = Locale.TR.ToString(),
            ConversationId = request.ConversationId,
            PaymentId = request.ProviderPaymentId,
            Ip = request.IpAddress,
            Reason = request.Reason,
            Description = request.Description
        };

        request.Type = "Cancel";

        try
        {
            var result = await Task.Run(() =>
                Cancel.Create(cancelRequest, GetOptions()));

            return MapRefundResponse(result, request, "İptal işlemi başarısız oldu.");
        }
        catch (Exception ex)
        {
            return new PaymentRefundResultDto
            {
                Success = false,
                PaymentId = request.PaymentId,
                Type = "Cancel",
                Amount = request.Amount,
                Currency = request.Currency,
                OutcomeUnknown = true,
                ErrorMessage = $"iyzico'ya ulaşılamadı; iptalin sonucu bilinmiyor ({ex.GetBaseException().Message}). iyzico panelinden kontrol edin.",
                RawResponse = SafeSerialize(new
                {
                    Exception = ex.GetType().FullName,
                    Message = ex.GetBaseException().Message
                })
            };
        }
    }
}
