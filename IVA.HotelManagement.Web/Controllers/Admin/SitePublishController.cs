using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Misafir sitesinin yayın kontrol listesi. Sihirbaz "Paneli aç, siteyi sonra yayınla" ile bitince site "Yakında"
/// sayfasında kalır; sahip eksikleri panelde tamamlayıp buradan yayınlar. Gerekli maddeler eksikken yayın reddedilir.
/// </summary>
[Authorize]
[Route("Admin/SitePublish")]
public sealed class SitePublishController(PublishReadinessService readiness, ISiteSettingService settings) : Controller
{
    [HttpGet("")]
    [RequirePermission("settings.view")]
    public async Task<IActionResult> Index()
    {
        ViewBag.Published = SitePublication.IsPublicOpen("true", await settings.GetValueAsync(SitePublication.PublishedKey));
        // Tanıtım şeridi platformdan açılır; sahip burada görür, kapatamaz (docs/GUEST_ROOM_CARDS.md §5).
        ViewBag.DemoNotice = (await settings.GetValueAsync(SiteDemoNotice.EnabledKey))?.Trim() == "1";
        return View("~/Views/Admin/SitePublish/Index.cshtml", await readiness.EvaluateAsync());
    }

    [HttpPost("Publish")]
    [RequirePermission("settings.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Publish()
    {
        var result = await readiness.EvaluateAsync();
        if (!result.CanPublish)
        {
            TempData["ErrorMessage"] = "Site yayınlanamadı. Eksik: " + string.Join(", ", result.MissingRequired.Select(i => i.Label)) + ".";
            return Redirect("/Admin/SitePublish");
        }

        await settings.SetValueAsync(SitePublication.PublishedKey, "true");
        await settings.SetValueAsync(SitePublication.PublishedAtKey, DateTime.UtcNow.ToString("O"));
        TempData["SuccessMessage"] = "Siteniz yayında. Misafirler artık rezervasyon yapabilir.";
        return Redirect("/Admin/SitePublish");
    }
}
