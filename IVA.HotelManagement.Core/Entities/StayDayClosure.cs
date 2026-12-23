namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage: gün kuralı (oda başına, tenant kapsamlı). Gün başına satır (oda + gün tekil). <see cref="ClosedToArrival"/>: o gün
/// hiçbir konaklama başlayamaz; <see cref="ClosedToDeparture"/>: o gün hiçbir konaklama bitemez (çıkış tarihi olamaz);
/// <see cref="StopSell"/>: o gece satılmaz (misafir sitesi ve acente o geceyi içeren konaklamayı alamaz, panel uyarır; oda
/// bloke edilmez, stok düşmez). Üçü de kapalıysa satır tutulmaz (silinir). Ekleme Fiyatlandırma sayfasından
/// (<c>StayRuleService.SetDayClosuresAsync</c> / <c>SetStopSellAsync</c>, isteğe bağlı haftanın günleri; her işlem yalnız kendi
/// alanlarını değiştirir); hesap <c>StayRules</c>; Channex <c>closed_to_arrival</c> / <c>closed_to_departure</c> / <c>stop_sell</c>.
/// </summary>
public class StayDayClosure : BaseEntity
{
    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    /// <summary>Gün (saat yok).</summary>
    public DateTime Date { get; set; }

    public bool ClosedToArrival { get; set; }
    public bool ClosedToDeparture { get; set; }

    /// <summary>O gece satışa kapalı (stop sell).</summary>
    public bool StopSell { get; set; }
}
