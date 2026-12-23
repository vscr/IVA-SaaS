using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IPageService
{
    /// <summary>Yönetim listesi — yayınlanmamışlar dahil.</summary>
    Task<List<PageListDto>> GetAllAsync();

    /// <summary>Menü/altbilgi bağlantıları — yalnızca yayındakiler, sıraya göre.</summary>
    Task<List<PageListDto>> GetNavigationPagesAsync(string languageCode);

    /// <summary>Misafire basılacak sayfa. Yayında değilse null döner.</summary>
    Task<PageDetailDto?> GetBySlugAsync(string slug, string languageCode);

    /// <summary>Panel formu için sayfanın tüm dilleriyle birlikte hali.</summary>
    Task<PageEditDto?> GetForEditAsync(int id);

    Task<PageSaveResult> CreateAsync(PageEditDto dto);
    Task<PageSaveResult> UpdateAsync(PageEditDto dto);
    Task<bool> DeleteAsync(int id);

    /// <summary>Eksik yasal sayfaları (LegalDrafts) yayında olmayan taslak olarak açar; açılan sayı döner.</summary>
    Task<int> CreateMissingLegalPagesAsync();

    /// <summary>Galeriye görsel ekler; sıralama sona eklenir.</summary>
    Task<int> AddImageAsync(int pageId, string filePath, string? altText);
    Task<string?> DeleteImageAsync(int pageId, int imageId);
    Task UpdateImageOrderAsync(int pageId, IReadOnlyList<int> orderedImageIds);
    Task UpdateImageTextAsync(int pageId, int imageId, string? altText, string? caption, GalleryCategory category);

    /// <summary>Sitemap için yayındaki sayfaların slug listesi.</summary>
    Task<List<string>> GetPublishedSlugsAsync();
}
