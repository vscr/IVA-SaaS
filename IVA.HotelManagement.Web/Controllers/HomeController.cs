using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Helpers;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IVA.HotelManagement.Web.Controllers;

public class HomeController : Controller
{
    // Ana sayfa galerisinde gösterilecek en fazla fotoğraf; tamamı galeri sayfasında.
    private const int HomeGalleryLimit = 9;  // ızgaranın bir tam döngüsü (4 + 3 + 2)

    private readonly IRoomService _roomService;
    private readonly ISiteSettingService _siteSettingService;
    private readonly IPageService _pageService;

    public HomeController(IRoomService roomService, ISiteSettingService siteSettingService, IPageService pageService)
    {
        _roomService = roomService;
        _siteSettingService = siteSettingService;
        _pageService = pageService;
    }

    public async Task<IActionResult> Index()
    {
        var lang = HttpContext.Items["Lang"]?.ToString() ?? "tr";
        var settings = await _siteSettingService.GetAllAsync();

        ViewData["MetaDescription"] = settings.GetValueOrDefault($"meta_description_{lang}")
            ?? settings.GetValueOrDefault("meta_description_tr");
        ViewData["OgImage"] = new[]
        {
            settings.GetValueOrDefault("og_image_url"),
            IVA.HotelManagement.Core.Helpers.HeroSlides.FromSettings(settings).FirstOrDefault(),
            settings.GetValueOrDefault("logo_url")
        }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        var rooms = await _roomService.GetAllActiveRoomsAsync(lang);
        ViewBag.HomeGallery = await LoadHomeGalleryAsync(lang);
        return View(rooms);
    }

    // ===== İLETİŞİM (Heritage) =====
    // Form iletişim sayfasından gönderilir. contact.js sonucu yerinde gösterir; JS yoksa normal
    // gönderim iletişim sayfasına döner. Mesaj otelin tenant'ına yazılır (tenant filtresi/yazma koruması).
    [HttpGet("/iletisim")]
    public async Task<IActionResult> Iletisim()
    {
        ViewBag.PrivacySlug = (await _pageService.GetAllAsync())
            .FirstOrDefault(p => p.IsPublished && p.LegalDocument == LegalDrafts.Privacy)?.Slug;
        return View();
    }

    [HttpPost("/Home/Contact")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("contactByIp")]
    public async Task<IActionResult> Contact(ContactMessageSubmission form,
        [FromServices] IContactMessageService contactService, [FromServices] ITranslator t)
    {
        var lang = HttpContext.Items["Lang"]?.ToString() ?? "tr";
        var result = await contactService.SubmitAsync(form, lang);
        var errors = result.ErrorKeys.ToDictionary(kv => kv.Key, kv => t[kv.Value]);

        if (Request.Headers.XRequestedWith == "XMLHttpRequest")
            return Json(new { success = result.Success, message = result.Success ? t["contact.sent"] : null, errors });

        if (result.Success)
        {
            TempData["ContactSuccess"] = t["contact.sent"];
        }
        else
        {
            TempData["ContactError"] = string.Join(" ", errors.Values.Distinct());
            TempData["ContactForm"] = System.Text.Json.JsonSerializer.Serialize(
                new ContactFormEcho(form.Name, form.Email, form.Phone, form.Message, form.AcceptPrivacy));
        }
        return Redirect(t.Url("/iletisim") + "#contactForm");
    }

    // Heritage: ana sayfa galerisi panelde yönetilen galeri türü sayfadan beslenir (GuestGallery; Hakkımızda ile ortak).
    private Task<HomeGalleryModel?> LoadHomeGalleryAsync(string lang) =>
        GuestGallery.LoadAsync(_pageService, lang, HomeGalleryLimit);

    // Heritage: /Error istisna (UseExceptionHandler); /Error/{kod} gövdesiz 4xx/5xx yanıtı (yalnız misafir
    // sayfaları, bkz. ApplicationBuilderExtensions). Yeniden çalıştırmada özgün durum kodu korunur.
    [Route("/Home/Error")]
    [Route("/Error")]
    [Route("/Error/{code:int}")]
    public IActionResult Error(int? code)
    {
        return View(new ErrorViewModel
        {
            StatusCode = code,
            // 404'te referans kodu misafire bir şey söylemez; yalnız gerçek hatada gösterilir.
            RequestId = code is >= 400 and < 500
                ? null
                : System.Diagnostics.Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });
    }
}
