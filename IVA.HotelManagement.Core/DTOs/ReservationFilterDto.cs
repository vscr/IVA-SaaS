using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

public class ReservationFilterDto
{
    public string? SearchTerm { get; set; }
    public int? RoomId { get; set; }
    public ReservationStatus? Status { get; set; }
    public string? Source { get; set; }
    public PaymentFilterOption? PaymentStatus { get; set; }
    /// <summary>İptal edilmiş rezervasyonları filtre sonuçlarından hariç tutar (hızlı filtre: "İptalleri Dahil Etme").</summary>
    public bool? ExcludeCancelled { get; set; }
    /// <summary>Giriş yapmış (CheckedIn) ama çıkış tarihi geçmiş, henüz "Çıkış Yaptı" işaretlenmemiş kayıtlar.</summary>
    public bool? OverdueCheckout { get; set; }
    /// <summary>Çıkış tarihi bugün olan, iptal edilmemiş rezervasyonlar (hızlı filtre: "Bugün Çıkış").</summary>
    public bool? CheckoutToday { get; set; }
    /// <summary>Şu an tesiste olanlar: CheckInDate &lt;= bugün &lt; CheckOutDate, iptal edilmemiş (hızlı filtre: "Konaklayanlar").</summary>
    public bool? CurrentlyStaying { get; set; }
    /// <summary>Yalnız acente portalından gelen kayıtlar (<c>AgencyId</c> dolu); "Bekleyen Acente Onayları" listesi (Acente A-0).</summary>
    public bool? AgencyOnly { get; set; }
    public DateTime? DateFrom { get; set; }
    public DateTime? DateTo { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public string? SortBy { get; set; } = "CreatedAt";
    public string? SortDir { get; set; } = "desc";
}