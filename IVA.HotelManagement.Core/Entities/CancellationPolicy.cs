using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

// Heritage: sezona göre iptal / ön ödeme koşulu (otel geneli, tenant kapsamlı).
// RoomPricing'deki sezonlarla karıştırma: orası oda başına FİYAT aralığı, burası otelin tamamı için KOŞUL aralığı.
// Tarihler açıkça girilir (yıla göre tekrarlamaz); 31 Aralık'ı aşan sezonlarda yıl sınırı sorunu çıkmasın diye
// otel her yıl kendi aralığını girer. Koşul rezervasyona metin olarak dondurulur; sezonu değiştirmek ya da
// silmek mevcut rezervasyonları etkilemez.
public class CancellationPolicy : BaseEntity
{
    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Sezonun ilk günü (dahil) — giriş tarihine göre eşleştirilir.</summary>
    public DateTime StartDate { get; set; }

    /// <summary>Sezonun son günü (dahil).</summary>
    public DateTime EndDate { get; set; }

    /// <summary>Girişten kaç gün öncesine kadar ücretsiz iptal.</summary>
    public int FreeCancellationDays { get; set; }

    /// <summary>Ön ödeme tutarı kaç gecelik konaklamaya karşılık geliyor.</summary>
    public int PrepaymentNights { get; set; }

    /// <summary>Misafire gösterilen ek açıklama (isteğe bağlı).</summary>
    [MaxLength(500)]
    public string? Note { get; set; }

    public bool IsActive { get; set; } = true;

    /// <summary>Aynı güne birden çok sezon denk gelirse küçük sıra numarası kazanır.</summary>
    public int SortOrder { get; set; }

    /// <summary>Misafir diline göre ad ve not (varsayılan dilin metni Name/Note'tadır).</summary>
    public ICollection<CancellationPolicyTranslation> Translations { get; set; } = new List<CancellationPolicyTranslation>();
}

// Ad çevrilmemişse misafire genel "sezon koşulları" etiketi, not çevrilmemişse Türkçe not gösterilir.
public class CancellationPolicyTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int CancellationPolicyId { get; set; }
    public CancellationPolicy CancellationPolicy { get; set; } = null!;

    public int LanguageId { get; set; }
    public Language Language { get; set; } = null!;

    [MaxLength(100)]
    public string? Name { get; set; }

    [MaxLength(500)]
    public string? Note { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
