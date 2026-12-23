using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

/// <summary>
/// Misafir sitesi üst menüsü (_SiteHeader). <see cref="Variant"/> temanın <c>theme_layout_header</c> değeridir
/// (classic / centered / minimal); bugün yalnız classic yerleşimi var, diğerleri R2'de aynı partial'a eklenir.
/// </summary>
public sealed record SiteHeaderModel(
    string Variant,
    string SiteName,
    string BrandFirst,
    string BrandRest,
    string LogoUrl,
    bool OverHero,
    string ContactPhone,
    string PhoneRaw,
    string ContactEmail,
    IReadOnlyList<PageListDto> MenuPages,
    IReadOnlyList<LanguageDto> Languages,
    string CurrentPath,
    bool ShowPanelLink,
    bool ShowLoginLink);
