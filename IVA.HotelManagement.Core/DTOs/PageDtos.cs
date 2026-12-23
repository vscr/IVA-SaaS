using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

// 24.09.2026: CMS sayfaları. Liste = yönetim ekranı ve menü/altbilgi bağlantıları için hafif
// gösterim; Detay = misafire basılan sayfa; Edit = panel formunun taşıdığı hal (çeviriler dahil).

public class PageListDto
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public PageType PageType { get; set; }
    public string Title { get; set; } = string.Empty;
    /// <summary>Menüde gösterilecek ad (MenuTitle boşsa Title).</summary>
    public string MenuTitle { get; set; } = string.Empty;
    public bool IsPublished { get; set; }
    public bool ShowInMenu { get; set; }
    public bool ShowInFooter { get; set; }
    public int SortOrder { get; set; }
    public string? LegalDocument { get; set; }
    public int ImageCount { get; set; }
    public DateTime? UpdatedAt { get; set; }

    /// <summary>Çevirisi tam olan dil kodları — panelde eksik çeviri göstergesi için.</summary>
    public List<string> TranslatedLanguages { get; set; } = [];
}

public class PageImageDto
{
    public int Id { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string? AltText { get; set; }
    public string? Caption { get; set; }
    public int DisplayOrder { get; set; }
    public GalleryCategory Category { get; set; }
}

public class PageDetailDto
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public PageType PageType { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Content { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CoverImagePath { get; set; }
    /// <summary>Yasal belge türü; metin boşsa taslak bu türe göre basılır.</summary>
    public string? LegalDocument { get; set; }
    public List<PageImageDto> Images { get; set; } = [];

    /// <summary>
    /// 02.10.2026 (Bulgular B-13): istenen dilde başlık ya da içerik girilmemiş, varsayılan dildeki özgün metin gösteriliyorsa
    /// o dilin kodu (sayfa "bu dilde henüz girilmedi" notu basar); çeviri tamsa null.
    /// </summary>
    public string? FallbackLanguageCode { get; set; }
}

public class PageTranslationDto
{
    public string LanguageCode { get; set; } = string.Empty;
    public string LanguageName { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Content { get; set; }
    public string? MenuTitle { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
}

public class PageEditDto
{
    public int Id { get; set; }
    public string Slug { get; set; } = string.Empty;
    public PageType PageType { get; set; } = PageType.Content;
    public string Title { get; set; } = string.Empty;
    public string? Content { get; set; }
    public string? MenuTitle { get; set; }
    public string? MetaTitle { get; set; }
    public string? MetaDescription { get; set; }
    public string? CoverImagePath { get; set; }
    public bool IsPublished { get; set; }
    public bool ShowInMenu { get; set; }
    public bool ShowInFooter { get; set; }
    public int SortOrder { get; set; }
    public string? LegalDocument { get; set; }

    public List<PageTranslationDto> Translations { get; set; } = [];
    public List<PageImageDto> Images { get; set; } = [];
}

/// <summary>Kaydetme sonucu — slug çakışması/geçersizliği istisna yerine mesajla döner.</summary>
public record PageSaveResult(bool Success, string? ErrorMessage = null, int PageId = 0)
{
    public static PageSaveResult Ok(int pageId) => new(true, null, pageId);
    public static PageSaveResult Fail(string message) => new(false, message);
}
