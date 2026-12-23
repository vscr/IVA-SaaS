using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

// Heritage: fiyat planı (otel geneli, tenant kapsamlı). Mevcut fiyat "Standart" plandır (kayıt yok); burada tanımlanan
// planlar Standart fiyattan yüzdeyle türetilir (RatePlanPricing) — ayrı fiyat tablosu yok. Plan yalnız iptal kuralını
// farklılaştırır: sezon koşulu ya da "iade edilmez". Rezervasyona adıyla dondurulur (Reservation.RatePlanName /
// NonRefundable); planı değiştirmek ya da silmek mevcut rezervasyonları etkilemez. Varsayılan olarak Channex'e gönderilmez;
// SellOnChannels işaretliyse her Channex oda tipinde ayrı bir rate plan olarak satılır (ChannelRoomTypeRatePlan).
// Pansiyon tipi (BoardType) boşsa "Standart'la aynı": odanın kahvaltı kutusunu alır (BoardTypes.Effective).
public class RatePlan : BaseEntity
{
    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Standart fiyata uygulanan yüzde: eksi indirim (-10 = %10 indirim), artı ek ücret.</summary>
    public decimal AdjustmentPercent { get; set; }

    /// <summary>İade edilmez: ücretsiz iptal yok, ön ödeme konaklamanın tamamı.</summary>
    public bool NonRefundable { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Kanal yöneticisinde (Channex → OTA) ek fiyat planı olarak satılır. Varsayılan kapalı; Standart her zaman gönderilir.</summary>
    public bool SellOnChannels { get; set; }

    public int SortOrder { get; set; }

    /// <summary>Pansiyon tipi; boş = Standart'la aynı (odanın "Standart fiyata kahvaltı dahil" kutusu).</summary>
    public IVA.HotelManagement.Core.Enums.BoardType? BoardType { get; set; }

    /// <summary>"Dahil olanlar" kısa notu (varsayılan dilde; ör. "Akşam yemeği 19:00–21:30, içecekler hariç").</summary>
    [MaxLength(200)]
    public string? IncludesNote { get; set; }

    /// <summary>Misafir diline göre ad (varsayılan dilin adı Name'de).</summary>
    public ICollection<RatePlanTranslation> Translations { get; set; } = new List<RatePlanTranslation>();
}

// Ad çevrilmemişse misafire genel etiket gösterilir ("İade edilmez fiyat" ya da "Özel fiyat"); Türkçe ad yabancı dilde görünmez.
public class RatePlanTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int RatePlanId { get; set; }
    public RatePlan RatePlan { get; set; } = null!;

    public int LanguageId { get; set; }
    public Language Language { get; set; } = null!;

    [MaxLength(100)]
    public string? Name { get; set; }

    [MaxLength(200)]
    public string? IncludesNote { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
