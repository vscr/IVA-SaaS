using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Misafir ödeme sayfasının biçimi: sağlayıcının formu sayfaya gömülür ya da tarayıcı bankanın sayfasına gönderilir.</summary>
public enum PaymentCheckoutKind
{
    /// <summary>Sağlayıcının ödeme formu sayfaya gömülür (iyzico Checkout Form).</summary>
    Embedded,
    /// <summary>Gizli form bankanın 3D sayfasına otomatik gönderilir (NestPay 3D Pay Hosting, P-b).</summary>
    RedirectPost
}

public interface IPaymentService
{
    string ProviderName { get; }
    /// <summary>Sağlayıcı bu sunucuda ödeme almaya hazır mı. Modül yetkisinden ayrıdır.</summary>
    bool IsConfigured => true;
    /// <summary>Bu örneğin bağlı olduğu sağlayıcı hesabının gizli olmayan kimliği; ödeme kaydına yazılır.</summary>
    string? AccountRef => null;
    /// <summary>Misafir ödeme sayfasının biçimi. iyzico gömülü formdur.</summary>
    PaymentCheckoutKind CheckoutKind => PaymentCheckoutKind.Embedded;
    Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request);
    Task<PaymentResultDto> VerifyAsync(string token);
    /// <summary>Read an existing provider payment; never starts a charge or refund. Unsupported providers fail closed.</summary>
    Task<PaymentResultDto> VerifyByPaymentIdAsync(string paymentId, string conversationId) =>
        Task.FromResult(new PaymentResultDto { ErrorMessage = "Bu sağlayıcı işlem kimliğiyle doğrulamayı desteklemiyor." });
    /// <summary>
    /// Bankanın tarayıcı üzerinden POST ettiği dönüş alanlarını, bekleyen ödeme kaydına karşı imzayla doğrular.
    /// iyzico bugünkü belirteç yolunu (<see cref="VerifyAsync"/>) kullanır; desteklemeyen sağlayıcı kapalı kalır.
    /// </summary>
    Task<PaymentResultDto> VerifyCallbackAsync(IReadOnlyDictionary<string, string?> fields, Payment payment) =>
        Task.FromResult(new PaymentResultDto { ErrorMessage = "Bu sağlayıcı form dönüşünü desteklemiyor." });
    /// <summary>Sipariş numarasıyla sağlayıcıdan durum okur; para hareketi yapmaz ("İnceleme gerekli" mutabakatı).</summary>
    Task<PaymentResultDto> QueryStatusAsync(string orderId) =>
        Task.FromResult(new PaymentResultDto { ErrorMessage = "Bu sağlayıcı sipariş numarasıyla durum sorgusunu desteklemiyor." });
    Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request);
    Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request);
}
