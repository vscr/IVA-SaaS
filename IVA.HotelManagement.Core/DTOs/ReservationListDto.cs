namespace IVA.HotelManagement.Core.DTOs;

public class ReservationListDto
{
    public int Id { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public string? GuestPhone { get; set; }
    public string? GuestEmail { get; set; }
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int NightCount { get; set; }
    public decimal TotalPrice { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal RemainingBalance { get; set; }
    public string Status { get; set; } = string.Empty;
    public string StatusRaw { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string PaymentMethod { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    // Beklemedeki kartla ödemeli rezervasyonun ödeme durumu (Heritage rozeti, satış 5b).
    public IVA.HotelManagement.Core.Helpers.GuestCardPaymentState CardPaymentState { get; set; }

    // ===== Misafir rozetleri (Heritage Faz 6.8b; GuestBadges) =====
    /// <summary>Bu girişten önce iptal dışı, acente dışı başka konaklaması var — "Eski Misafir" etiketi.</summary>
    public bool IsReturningGuest { get; set; }
    public int PreviousStayCount { get; set; }
    /// <summary>Misafir kara listede (GuestProfile) — kırmızı rozet.</summary>
    public bool IsBlacklistedGuest { get; set; }

    // Çeviriden bağımsız ham değerler (listede mantık kontrolü için; Heritage T3b).
    public string SourceRaw { get; set; } = string.Empty;
    public string PaymentMethodRaw { get; set; } = string.Empty;

    // ===== Grup rezervasyonu (web sitesi çoklu oda, ExternalId "GRP-…") =====
    /// <summary>Grubun kimliği; tek rezervasyonda null.</summary>
    public string? GroupId { get; set; }
    /// <summary>Gruptaki toplam oda kaydı (iptaller dahil, sayfada görünmeyenler de sayılır).</summary>
    public int GroupSize { get; set; }

    // ===== Satır altı açılır detay =====
    /// <summary>Çocuk yaşları ("3,8"). Yaşsız eski kayıtta boş.</summary>
    public string? ChildAges { get; set; }
    /// <summary>Seçilen ek hizmetler (TotalPrice'a dahil).</summary>
    public List<ReservationExtraServiceLineDto> ExtraServices { get; set; } = [];
    public decimal ExtraServicesTotal => ExtraServices.Sum(x => x.TotalAmount);

    // ===== Fiyat planı (açılır detayın "Rezervasyon" kartı; ReservationPlanText) — rezervasyon anında dondurulan değerler =====
    public string? RatePlanName { get; set; }
    public bool NonRefundable { get; set; }
    public IVA.HotelManagement.Core.Enums.BoardType? BoardType { get; set; }
    public bool BreakfastIncluded { get; set; }
    public IVA.HotelManagement.Core.Helpers.ReservationPriceOrigin PriceOrigin { get; set; }
}
