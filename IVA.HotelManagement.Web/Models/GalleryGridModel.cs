using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

/// <summary>Galeri ızgarası (_GalleryGrid): CMS galeri sayfası ve ana sayfa galerisi ortak.</summary>
public sealed record GalleryGridModel(
    IReadOnlyList<PageImageDto> Images,
    string FallbackAlt,
    bool ShowCaptions = false,
    int EagerCount = 0);

/// <summary>Ana sayfa galeri bölümü: galeri sayfasının ilk fotoğrafları + tamamına bağlantı.</summary>
public sealed record HomeGalleryModel(string Title, string Slug, IReadOnlyList<PageImageDto> Images, int TotalCount);
