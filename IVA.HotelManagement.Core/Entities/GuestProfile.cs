using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Heritage misafir profili (Faz 6.8b): misafire işletmenin notu ve kara liste işareti. Misafirin kendisi ayrı kayıt değildir;
/// rezervasyonlar <see cref="IVA.HotelManagement.Core.Helpers.GuestKey"/> ile gruplanır, bu satır yalnız o anahtara bağlı notu
/// tutar. Satır yalnız not ya da kara liste girildiğinde oluşur. SaaS: otele ait (anahtar otel içinde tekil).
/// </summary>
public class GuestProfile : BaseEntity
{
    [Required, MaxLength(160)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Note { get; set; }

    /// <summary>Kara liste: panelde rezervasyon açarken/düzenlerken uyarı, listelerde kırmızı rozet. Misafir sitesini engellemez.</summary>
    public bool IsBlacklisted { get; set; }

    [MaxLength(100)]
    public string? UpdatedBy { get; set; }
}
