// IVA.HotelManagement.Core/Interfaces/IPaymentManagementService.cs
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IPaymentManagementService
{
    /// <param name="mode">"full" (kalanın tamamı) ya da "deposit" (dondurulan ön ödeme, PrepaymentDeposit).</param>
    Task<PaymentInitResultDto> StartPaymentAsync(int reservationId, string baseUrl, string ipAddress, string lang, string mode = "full", decimal? customAmount = null, string currency = "TRY");
    /// <summary>Ödeme özet adımı (Heritage CheckoutSummary): StartPaymentAsync ile aynı hesap, yan etkisiz.</summary>
    Task<PaymentQuoteDto> QuotePaymentAsync(int reservationId, string mode = "full", decimal? customAmount = null, string currency = "TRY");
    /// <summary>ReservationId is non-zero only after the provider token matched the stored checkout binding;
    /// AccessToken is then that reservation's guest link token for the browser redirect.</summary>
    Task<(bool Success, string? ErrorMessage, int ReservationId, string? AccessToken)> CompletePaymentAsync(string token, string conversationId);
    /// <summary>Tenant-bound, token-bound NestPay form callback. Unverified returns have ReservationId zero.</summary>
    Task<(bool Success, string? ErrorMessage, int ReservationId, string? AccessToken)> CompleteFormPaymentAsync(
        string token, string conversationId, IReadOnlyDictionary<string, string?> fields) =>
        Task.FromResult<(bool, string?, int, string?)>((false, "Ödeme bildirimi doğrulanamadı.", 0, null));
    /// <summary>Requery an uncredited iyzico ReviewRequired payment; context is the displayed tenant/group room.</summary>
    Task<(bool Success, string? ErrorMessage)> ReconcileReviewRequiredAsync(int paymentId, int reservationId, string actor);
    Task<PaymentRefundResultDto> RefundPaymentAsync(PaymentRefundRequestDto request);
    /// <summary>İptal akışında kart ödemelerinin tamamını veya yalnız bir grup odasının ödenen payını iade eder.</summary>
    Task<(bool Success, string? ErrorMessage, decimal RefundedTotal)> RefundAllForReservationAsync(
        int reservationId, string ipAddress, bool wholeGroup = false, string? actor = null);
    /// <summary>Sonucu bilinmeyen ya da yarıda kalmış iadenin yönetici kararı: gerçekleşti (bakiye düşer) / gerçekleşmedi.</summary>
    Task<(bool Success, string? ErrorMessage)> ResolveRefundAsync(int refundId, bool refundApplied, string resolvedBy);
    Task<IReadOnlyList<PaymentRefundListDto>> GetRefundHistoryAsync(int reservationId);
    Task<IReadOnlyList<PaymentRecordDto>> GetPaymentsAsync(int reservationId);
}
