namespace IVA.HotelManagement.Core.DTOs;

public class ReservationConfirmDto
{
    public int ReservationId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int NightCount { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string? GuestPhone { get; set; }
    public string? GuestEmail { get; set; }
    public string? PassportNumber { get; set; }
    public IVA.HotelManagement.Core.Enums.GuestDocumentType? IdentityDocumentType { get; set; }
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public List<int>? ChildAges { get; set; }
    public decimal TotalPrice { get; set; }
    public string Currency { get; set; } = "TL";
    public string PaymentMethod { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public decimal PaidAmount { get; set; }
    public DateTime CreatedAt { get; set; }
    public string StatusRaw { get; set; } = string.Empty; // "Confirmed", "Pending" vb. - mantık kontrolü için
    public bool InvoiceIssued { get; set; }
    public string PaymentMethodRaw { get; set; } = string.Empty; // "CreditCard","BankTransfer","WesternUnion" - timeout mantığı için
    // Guest link secret; only rendered to viewers who already passed the token or staff-session check.
    public string? AccessToken { get; set; }
    // Website multi-room group key ("GRP-…"); null for single reservations.
    public string? GroupKey { get; set; }

    // Rezervasyon anında dondurulan iptal/ön ödeme koşulu (Heritage); panelden girilen kayıtlarda boş.
    public string? CancellationPolicyName { get; set; }
    public DateTime? FreeCancellationUntil { get; set; }
    public int PrepaymentNights { get; set; }
    public decimal PrepaymentAmount { get; set; }
    public string? CancellationPolicyText { get; set; }

    // Dondurulan fiyat planı (Heritage); Standart fiyatta boş.
    public string? RatePlanName { get; set; }
    public bool NonRefundable { get; set; }
    /// <summary>Dondurulan pansiyon tipi; eski/kanal/acente kaydında boş (o zaman BreakfastIncluded'a bakılır).</summary>
    public IVA.HotelManagement.Core.Enums.BoardType? BoardType { get; set; }
    public bool BreakfastIncluded { get; set; }
    /// <summary>Fiyatın kaynağı (site/panel, kanal, acente); plan dondurulmamışsa "Fiyat planı" satırı buna göre yazılır.</summary>
    public IVA.HotelManagement.Core.Helpers.ReservationPriceOrigin PriceOrigin { get; set; }

    // Dondurulan vergi oranları (Heritage TaxPolicy); null = döküm yok. Ek hizmetler dökümde ayrı tek satırdır.
    public decimal? TaxVatRate { get; set; }
    public decimal? TaxAccommodationRate { get; set; }
    public decimal ExtrasTotal { get; set; }
    // Reservation-time snapshots; never substitute current catalog names or prices.
    public List<ReservationExtraServiceLineDto> ExtraServices { get; set; } = [];

    // Koşul onayının anı (UTC; Heritage LegalConsent). Yalnız misafir sitesi kaydında dolu.
    public DateTime? TermsAcceptedAt { get; set; }
    public string? TermsVersion { get; set; }
    public string? TermsLanguage { get; set; }

    // Misafirin takip sayfasından bıraktığı iptal talebi (UTC + isteğe bağlı mesaj; tasarım T2c).
    public DateTime? CancellationRequestedAt { get; set; }
    public string? CancellationRequestMessage { get; set; }

    // Kartla ödemenin durumu (alınamadı / bekleniyor / kontrol ediliyor), ödeme kayıtlarından (Heritage, satış 5b).
    public IVA.HotelManagement.Core.Helpers.GuestCardPaymentState CardPaymentState { get; set; }
}
