using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Models;

namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Heritage: misafir sitesindeki galeri bölümleri (ana sayfa, Hakkımızda) panelde yönetilen galeri türü sayfadan beslenir; ayrı
/// panel alanı yok. Birden çok galeri sayfası olabileceği için en çok fotoğraflı olan seçilir (eşitlikte panel sırası).
/// Galeri yoksa ya da fotoğrafsızsa <c>null</c> (bölüm basılmaz).
/// </summary>
public static class GuestGallery
{
    public static async Task<HomeGalleryModel?> LoadAsync(IPageService pages, string lang, int limit)
    {
        var galleryPage = (await pages.GetAllAsync())
            .Where(p => p.IsPublished && p.PageType == PageType.Gallery && p.ImageCount > 0)
            .OrderByDescending(p => p.ImageCount)
            .ThenBy(p => p.SortOrder)
            .FirstOrDefault();
        if (galleryPage == null)
            return null;

        var detail = await pages.GetBySlugAsync(galleryPage.Slug, lang);
        if (detail == null || detail.Images.Count == 0)
            return null;

        return new HomeGalleryModel(detail.Title, detail.Slug, detail.Images.Take(limit).ToList(), detail.Images.Count);
    }
}
