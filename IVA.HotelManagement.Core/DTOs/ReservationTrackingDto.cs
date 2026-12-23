namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Misafir takip sayfası (Heritage). Yalnız misafir erişim belirteci (<c>?t=</c>) ile okunur; grupta tutarlar grup
/// toplamıdır.
/// </summary>
public class ReservationTrackingDto
{
    /// <summary>Misafir erişim belirteci; sayfadaki form ve bağlantılar bununla döner.</summary>
    public string AccessToken { get; set; } = string.Empty;
    public int ReservationId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public DateTime CheckInDate { get; set; }
    public DateTime CheckOutDate { get; set; }
    public int NightCount { get; set; }
    public string GuestName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public int ChildCount { get; set; }

    /// <summary>Enum adı ("Pending", "Confirmed"...) — görünüm dile göre çevirir.</summary>
    public string StatusRaw { get; set; } = string.Empty;

    public string PaymentMethodRaw { get; set; } = string.Empty;
    public decimal TotalPrice { get; set; }
    public decimal PaidAmount { get; set; }

    /// <summary>Kart ödemelerinden bugüne kadar iade edilen toplam.</summary>
    public decimal RefundedTotal { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>SaaS: kayıtlı iptal talebi (UTC); varsa talep düğmesi yerine "talebiniz alındı" gösterilir.</summary>
    public DateTime? CancellationRequestedAt { get; set; }

    /// <summary>İptal talebi rezervasyonu doğrudan iptal eder mi (beklemede, ödeme alınmamış ve ödemesi sürmüyor).</summary>
    public bool DirectCancel { get; set; }

    // Çoklu oda rezervasyonunda tüm odalar listelenir; tek odada Rooms boş kalır, RoomName kullanılır.
    public bool IsGroup { get; set; }
    public List<ReservationTrackingRoomDto> Rooms { get; set; } = new();
}

public class ReservationTrackingRoomDto
{
    public string RoomName { get; set; } = string.Empty;
    public int GuestCount { get; set; }
    public decimal TotalPrice { get; set; }
}
