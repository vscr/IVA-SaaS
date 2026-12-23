using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Web.Helpers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Controllers;

// Otelin panelden yönettiği içerik sayfaları (Heritage CMS). Adres kök seviyededir:
//   /hakkimizda (TR, önek yok) ve /en/hakkimizda (LanguageMiddleware öneki soyar).
// Sayfa sorgusu tenant filtresinden geçer; başka otelin aynı adresli sayfası görünmez.
public class PageController : Controller
{
    private readonly IPageService _pageService;
    private readonly ISiteSettingService _settings;
    private readonly IOptions<PaymentSettings>? _payment;

    private readonly IOnlinePaymentAvailability? _onlinePayment;
    private readonly IRoomService? _rooms;

    // Hakkımızda sayfasının galeri bölümü: galerinin ilk satırı (4'lü ızgara), tamamına bağlantı.
    private const int AboutGalleryLimit = 4;
    // Hakkımızda sayfasında öne çıkan olanak sayısı (odalarda en sık işaretlenenler).
    private const int AboutAmenityLimit = 8;

    public PageController(IPageService pageService, ISiteSettingService settings, IOptions<PaymentSettings>? payment = null,
        IOnlinePaymentAvailability? onlinePayment = null, IRoomService? rooms = null)
    {
        _onlinePayment = onlinePayment;
        _rooms = rooms;
        _pageService = pageService;
        _settings = settings;
        _payment = payment;
    }

    [HttpGet("/{slug:" + PageSlugRouteConstraint.Name + "}")]
    public async Task<IActionResult> Details(string slug)
    {
        var lang = HttpContext.Items["Lang"] as string ?? "tr";
        var page = await _pageService.GetBySlugAsync(slug, lang);
        if (page == null)
            return NotFound();

        // Yasal sayfanın metni panelde boşsa güncel ayarlarla doldurulan taslak basılır (LegalDrafts).
        // Taslağı olmayan dilde Türkçe taslak gösterilir ve sayfa bunu söyler.
        if (LegalDrafts.IsKnown(page.LegalDocument) && string.IsNullOrWhiteSpace(page.Content))
            GuestLegalDocuments.FillDraft(page, await _settings.GetAllAsync(),
                _onlinePayment == null || await _onlinePayment.IsAvailableAsync() ? _payment?.Value.ActiveProvider : null, lang);

        // Hakkımızda: otelin metni + veriden otomatik bölümler (docs/GUEST_CONTACT_ABOUT.md §3). Diğer sayfalar aynı kalır.
        if (AboutPage.Applies(page.Slug, page.PageType, page.LegalDocument))
            ViewBag.About = await BuildAboutAsync(page, lang);

        return View(page);
    }

    private async Task<AboutPageModel> BuildAboutAsync(PageDetailDto page, string lang)
    {
        var settings = await _settings.GetAllAsync();
        var rooms = _rooms == null ? [] : (await _rooms.GetAllActiveRoomsAsync(lang)).ToList();

        // Öne çıkan olanaklar: odalarda işaretlenmiş ortak havuz olanakları, en çok odada olan önce (eşitlikte panel sırası).
        var amenities = rooms
            .SelectMany(r => r.Amenities)
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.IconClass))
            .GroupBy(a => (Icon: a.IconClass.Trim(), Name: a.Name.Trim()))
            .OrderByDescending(g => g.Select(a => a.RoomId).Distinct().Count())
            .ThenBy(g => g.Min(a => a.SortOrder))
            .Take(AboutAmenityLimit)
            .Select(g => new AboutAmenity(g.Key.Icon, g.Key.Name))
            .ToList();

        // Kısa tanıtım cümlesi ana sayfayla aynı kaynaktan: Site Ayarları → slogan (yalnız Türkçe girilir).
        var tagline = lang == "tr" ? settings.GetValueOrDefault("site_tagline")?.Trim() : null;

        return new AboutPageModel(
            page,
            GuestContactInfo.FromSettings(settings, lang),
            rooms.Count,
            StayPolicy.ParseFlag(settings.GetValueOrDefault(StayPolicy.PetsKey)),
            amenities,
            await GuestGallery.LoadAsync(_pageService, lang, AboutGalleryLimit),
            string.IsNullOrWhiteSpace(tagline) ? null : tagline);
    }
}
