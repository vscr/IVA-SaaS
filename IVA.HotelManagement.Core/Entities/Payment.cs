using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class Payment : BaseEntity
{
    public int ReservationId { get; set; }

    [MaxLength(50)]
    public string Provider { get; set; } = string.Empty;

    // Ödemenin alındığı sağlayıcı hesabı (IPaymentService.AccountRef). Eski kayıtlarda boştur: etkin hesap kullanılır.
    [MaxLength(64)]
    public string? ProviderAccountRef { get; set; }

    [MaxLength(100)]
    public string? ProviderTransactionId { get; set; }

    [MaxLength(100)]
    public string? ProviderPaymentTransactionId { get; set; }

    [MaxLength(100)]
    public string ConversationId { get; set; } = string.Empty;

    // Only a digest is persisted; legacy attempts without a binding cannot be completed by callback.
    [MaxLength(64)]
    public string? CheckoutTokenHash { get; set; }

    public decimal Amount { get; set; }

    /// <summary>Ödeme açılırken sabitlenen kur: 1 ödeme birimi = kaç TRY. Eski TRY kayıtlarında 1.</summary>
    public decimal ExchangeRateToTry { get; set; } = 1m;

    public decimal RefundedAmount { get; set; }

    [MaxLength(10)]
    public string Currency { get; set; } = "TRY";

    [MaxLength(20)]
    public string Status { get; set; } = "Pending";

    [MaxLength(20)]
    public string RefundStatus { get; set; } = "None";

    [MaxLength(500)]
    public string? ErrorMessage { get; set; }

    public string? RawResponse { get; set; }

    public Reservation Reservation { get; set; } = null!;

    public ICollection<PaymentRefund> Refunds { get; set; } = new List<PaymentRefund>();
}
