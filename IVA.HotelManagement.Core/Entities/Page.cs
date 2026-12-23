using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Otelin panelden yönettiği içerik sayfası (Heritage CMS). Adres kök seviyededir
/// (/hakkimizda, /en/hakkimizda); slug yalnız tenant içinde benzersizdir ve PageSlug.IsValid'den
/// geçmeden kaydedilmez. Temel metin kurulum dilindedir, diğer diller PageTranslation'dadır.
/// </summary>
public class Page : BaseEntity
{
    [Required]
    [MaxLength(120)]
    public string Slug { get; set; } = string.Empty;

    public PageType PageType { get; set; } = PageType.Content;

    [Required]
    [MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    /// <summary>Serbest metin — SimpleMarkup ile HTML'e çevrilir. Ham HTML kabul edilmez.</summary>
    public string? Content { get; set; }

    /// <summary>Menü/altbilgi bağlantısında kullanılacak kısa ad; boşsa Title kullanılır.</summary>
    [MaxLength(60)]
    public string? MenuTitle { get; set; }

    [MaxLength(200)]
    public string? MetaTitle { get; set; }

    [MaxLength(400)]
    public string? MetaDescription { get; set; }

    /// <summary>Sayfa başındaki geniş görsel; boşsa sade başlık gösterilir.</summary>
    [MaxLength(500)]
    public string? CoverImagePath { get; set; }

    public bool IsPublished { get; set; }
    public bool ShowInMenu { get; set; }
    public bool ShowInFooter { get; set; }
    public int SortOrder { get; set; }

    /// <summary>
    /// Yasal belge türü (LegalDrafts.Privacy/DistanceSales/CancellationRefund); diğer sayfalarda null.
    /// Panelden yalnız "yasal taslak oluştur" ile atanır, formdan değiştirilmez. Metin boşsa misafire
    /// güncel ayarlarla doldurulan taslak basılır. Tenant içinde her türden en fazla bir sayfa.
    /// </summary>
    [MaxLength(40)]
    public string? LegalDocument { get; set; }

    public ICollection<PageTranslation> Translations { get; set; } = new List<PageTranslation>();
    public ICollection<PageImage> Images { get; set; } = new List<PageImage>();
}

/// <summary>Sayfanın bir dildeki karşılığı. Boş alan için sayfanın kendi metnine düşülür.</summary>
public class PageTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int PageId { get; set; }
    public Page Page { get; set; } = null!;

    public int LanguageId { get; set; }
    public Language Language { get; set; } = null!;

    [MaxLength(200)]
    public string? Title { get; set; }

    public string? Content { get; set; }

    [MaxLength(60)]
    public string? MenuTitle { get; set; }

    [MaxLength(200)]
    public string? MetaTitle { get; set; }

    [MaxLength(400)]
    public string? MetaDescription { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Galeri sayfasının görseli; dosya tenant'ın yükleme dizinindedir ve sayfayla silinir.</summary>
public class PageImage : BaseEntity
{
    public int PageId { get; set; }
    public Page Page { get; set; } = null!;

    [Required]
    [MaxLength(500)]
    public string FilePath { get; set; } = string.Empty;

    [MaxLength(200)]
    public string? AltText { get; set; }

    /// <summary>Görselin altında gösterilen kısa açıklama (isteğe bağlı).</summary>
    [MaxLength(300)]
    public string? Caption { get; set; }

    public int DisplayOrder { get; set; }

    public GalleryCategory Category { get; set; }
}
