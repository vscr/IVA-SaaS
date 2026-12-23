namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage: kalış süresi kuralı (oda başına, tenant kapsamlı). Girişi [StartDate, EndDate] (bitiş günü dahil) aralığına düşen
/// konaklama en az <see cref="MinNights"/>, en çok <see cref="MaxNights"/> gece olmalı (giriş gününe göre; Channex
/// <c>min_stay_arrival</c> / <c>max_stay</c>). Kural yoksa sınır yoktur. Aynı odada günler çakışmaz: yeni kural eskisinin o
/// günlerinde YALNIZ kendi alanını değiştirir — en az gece en çok geceyi, en çok gece en az geceyi korur
/// (Fiyatlandırma sayfası, <c>StayRuleService.SetMinStayAsync</c> / <c>SetMaxStayAsync</c>). Ortak hesap <c>StayRules</c>.
/// <para>Birlikte yaşama: satır en az gece, en çok gece ya da ikisini taşır. <see cref="MinNights"/> 1 = en az gece kuralı yok
/// (yalnız en çok gece olan satır; sütun eskisi gibi zorunlu kalır, eski sürüm 1'i zaten "kural yok" sayar).
/// <see cref="MaxNights"/> null = en çok gece kuralı yok (eski satırların hepsi). İkisi varsa en az ≤ en çok.</para>
/// </summary>
public class StayRestriction : BaseEntity
{
    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }

    /// <summary>En az gece; 1 = kural yok.</summary>
    public int MinNights { get; set; }

    /// <summary>En çok gece; null = kural yok.</summary>
    public int? MaxNights { get; set; }
}
