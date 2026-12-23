using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Ortak konum bölümü (<c>Views/Shared/_LocationMap.cshtml</c>): İletişim sayfasının en altında ve Hakkımızda sayfasında.
/// </summary>
public sealed record LocationMapModel(MapEmbed.GuestMap Map, string? Address, string Heading);

/// <summary>Hakkımızda sayfası (docs/GUEST_CONTACT_ABOUT.md §3): otelin metni + veriden otomatik bölümler.</summary>
public sealed record AboutPageModel(
    PageDetailDto Page,
    GuestContactInfo Contact,
    int UnitCount,
    bool? PetsAllowed,
    IReadOnlyList<AboutAmenity> Amenities,
    HomeGalleryModel? Gallery,
    string? Tagline)
{
    public bool HasFacts => UnitCount > 0 || Contact.StayTimes != null || PetsAllowed.HasValue;
}

public sealed record AboutAmenity(string IconClass, string Name);
