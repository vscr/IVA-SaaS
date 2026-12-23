namespace IVA.HotelManagement.Core.DTOs;

public class PaymentRequestDto
{
    public int ReservationId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    public string BuyerName { get; set; } = string.Empty;
    public string BuyerSurname { get; set; } = string.Empty;
    public string BuyerEmail { get; set; } = string.Empty;
    public string BuyerPhone { get; set; } = string.Empty;
    public string BuyerAddress { get; set; } = string.Empty;
    public string BuyerCity { get; set; } = string.Empty;
    public string CallbackUrl { get; set; } = string.Empty;
    public string ItemName { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string Locale { get; set; } = "tr";
}

public class PaymentInitResultDto
{
    public IVA.HotelManagement.Core.Interfaces.PaymentCheckoutKind CheckoutKind { get; set; }
    public string? RedirectUrl { get; set; }
    public IReadOnlyDictionary<string, string?>? RedirectFields { get; set; }
    public bool Success { get; set; }
    public string? CheckoutFormContent { get; set; }
    public string? Token { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>Ödeme özet adımında gösterilen tutar (Heritage). ChargeAmount seçilen para biriminde,
/// TRY alanları rezervasyon bakiyesinin para birimindedir.</summary>
public class PaymentQuoteDto
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public int ReservationId { get; set; }
    public string? GuestName { get; set; }
    /// <summary>Tek odada oda adı; grupta boş ("n oda").</summary>
    public string? RoomLabel { get; set; }
    public int RoomCount { get; set; } = 1;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    /// <summary>"full" | "deposit" | "custom"</summary>
    public string Kind { get; set; } = "full";
    public decimal ChargeAmount { get; set; }
    public string Currency { get; set; } = "TRY";
    public decimal ChargeAmountTry { get; set; }
    public decimal TotalAmountTry { get; set; }
    public decimal PaidAmountTry { get; set; }
    public decimal RemainingAmountTry { get; set; }
}

public class PaymentResultDto
{
    public bool Success { get; set; }
    public bool SignatureVerified { get; set; }
    public string? Token { get; set; }
    public string? BasketId { get; set; }
    public string? ConversationId { get; set; }
    public string? Currency { get; set; }
    public decimal BasketAmount { get; set; }
    public string? ProviderTransactionId { get; set; }
    public string? ProviderPaymentTransactionId { get; set; }
    public decimal PaidAmount { get; set; }
    public string? ErrorMessage { get; set; }
    public string? RawResponse { get; set; }
}

public class PaymentRefundRequestDto
{
    public string? ProviderOrderId { get; set; }
    public int PaymentId { get; set; }
    // Grup ödemesinde yalnız iptal edilen odanın payını düşürmek için; aynı grubun odası olmalı.
    public int? TargetReservationId { get; set; }
    /// <summary>Panel's displayed room; the payment must belong to this room or its current tenant-scoped group.</summary>
    public int? ContextReservationId { get; set; }
    public string? ProviderPaymentId { get; set; }
    public string? ProviderPaymentTransactionId { get; set; }
    public string ConversationId { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    public string Type { get; set; } = "Refund";
    public string Reason { get; set; } = "OTHER";
    public string? Description { get; set; }
    public string IpAddress { get; set; } = string.Empty;
    public string? CreatedBy { get; set; }
}

public class PaymentRefundResultDto
{
    public bool Success { get; set; }
    /// <summary>İstek sağlayıcıya gitmiş olabilir ama sonucu alınamadı (ağ/zaman aşımı, okunamayan yanıt). Kesin ret
    /// değildir: iade gerçekleşmiş de olabilir. Ödeme kilitlenir, yönetici sağlayıcı panelinden bakıp karar verir (Heritage).</summary>
    public bool OutcomeUnknown { get; set; }
    public int PaymentId { get; set; }
    public int? RefundId { get; set; }
    public string Type { get; set; } = "Refund";
    public string Status { get; set; } = "Failed";
    public string? ProviderPaymentId { get; set; }
    public string? ProviderPaymentTransactionId { get; set; }
    public string? ProviderReference { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    public string? ErrorMessage { get; set; }
    public string? RawResponse { get; set; }
}

public class PaymentRefundListDto
{
    public int Id { get; set; }
    public int PaymentId { get; set; }
    public int ReservationId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "TRY";
    public string Type { get; set; } = "Refund";
    public string Reason { get; set; } = "OTHER";
    public string? Description { get; set; }
    public string Status { get; set; } = "Pending";
    public string? ProviderReference { get; set; }
    public string? ErrorMessage { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
    /// <summary>Sonucu bilinmeyen ya da yarıda kalmış iade: panelde "gerçekleşti / gerçekleşmedi" kararı bekliyor.</summary>
    public bool AwaitingDecision { get; set; }
}

public class PaymentRecordDto
{
    public int Id { get; set; }
    public int ReservationId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string? ProviderTransactionId { get; set; }
    public decimal Amount { get; set; }
    public decimal RefundedAmount { get; set; }
    public decimal RefundableAmount => Math.Max(0, Amount - RefundedAmount);
    public bool IsGroupPayment { get; set; }
    public bool CanReconcileReview { get; set; }
    public bool RequiresManualRefund { get; set; }
    /// <summary>Remaining share of this payment in the displayed room, in payment currency.</summary>
    public decimal RoomRefundableAmount { get; set; }
    public decimal ExchangeRateToTry { get; set; } = 1m;
    public string Currency { get; set; } = "TRY";
    public string Status { get; set; } = "Pending";
    public string RefundStatus { get; set; } = "None";
    public DateTime CreatedAt { get; set; }
}
