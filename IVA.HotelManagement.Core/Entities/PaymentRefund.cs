using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class PaymentRefund : BaseEntity
{
    public int PaymentId { get; set; }
    public int ReservationId { get; set; }

    [MaxLength(50)]
    public string Provider { get; set; } = string.Empty;

    [MaxLength(100)]
    public string? ProviderPaymentId { get; set; }

    [MaxLength(100)]
    public string? ProviderPaymentTransactionId { get; set; }

    public decimal Amount { get; set; }

    [MaxLength(10)]
    public string Currency { get; set; } = "TRY";

    [MaxLength(20)]
    public string Type { get; set; } = "Refund";

    [MaxLength(30)]
    public string Reason { get; set; } = "OTHER";

    [MaxLength(500)]
    public string? Description { get; set; }

    [MaxLength(20)]
    public string Status { get; set; } = "Pending";

    [MaxLength(100)]
    public string? ProviderReference { get; set; }

    [MaxLength(500)]
    public string? ErrorMessage { get; set; }

    public string? RawResponse { get; set; }

    [MaxLength(100)]
    public string? CreatedBy { get; set; }

    // Sonucu bilinmeyen (ya da yarıda kalan) iadenin yönetici kararı (Heritage, satış 5c): gerçekleşti → Success,
    // gerçekleşmedi → Failed. Karar verilmemiş iade Unknown/Pending kalır ve ödemeyi kilitler.
    public DateTime? ResolvedAt { get; set; }

    [MaxLength(100)]
    public string? ResolvedBy { get; set; }

    public Payment Payment { get; set; } = null!;
    public Reservation Reservation { get; set; } = null!;
}

/// <summary>
/// Sonucu bilinmeyen iade durumları (Heritage PaymentStatuses.RefundUnknown/Refunding, 09.10.2026 satış 5c). Heritage'un ayrı
/// <c>PaymentRefundReview</c> tablosu yerine hedefin <see cref="PaymentRefund"/> kaydı niyet ve inceleme kaydıdır.
/// </summary>
public static class RefundStates
{
    /// <summary>PaymentRefund: sağlayıcı yanıtı alınamadı; iade gerçekleşmiş de olabilir.</summary>
    public const string Unknown = "Unknown";

    /// <summary>Payment: iade sağlayıcıya gönderiliyor (ya da sonuç kaydedilmeden süreç yarıda kaldı).</summary>
    public const string PaymentRefunding = "Refunding";

    /// <summary>Payment: sonucu bilinmeyen iade var; yeni iade ve yeni ödeme açılmaz, karar beklenir.</summary>
    public const string PaymentRefundUnknown = "RefundUnknown";

    /// <summary>Bu süreden uzun Refunding'de kalan ödeme yarıda kalmış sayılır ve karara açılır (yeniden gönderilmez).</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(15);
}
