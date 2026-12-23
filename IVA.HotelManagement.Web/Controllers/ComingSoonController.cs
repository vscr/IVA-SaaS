using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Controllers;

// Shown on a hotel's public front-end while its setup is still pending (multi-tenant mode).
// Once setup completes, the real site takes over and this simply forwards to the home page.
[AllowAnonymous]
[Route("Hazirlaniyor")]
public sealed class ComingSoonController(ApplicationDbContext db, ITenantContext tenant) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var settings = await db.SiteSettings.AsNoTracking()
            .Where(s => s.Key == SitePublication.SetupCompletedKey || s.Key == SitePublication.PublishedKey
                || s.Key == SiteBranding.NameKey || s.Key == SiteBranding.CompanyTitleKey)
            .ToDictionaryAsync(s => s.Key, s => (string?)s.Value);

        // Site açıksa gerçek siteye. Kurulum bitip site henüz yayınlanmadıysa (SitePublication) "Yakında" kalır.
        if (SitePublication.IsPublicOpen(settings.GetValueOrDefault(SitePublication.SetupCompletedKey),
                settings.GetValueOrDefault(SitePublication.PublishedKey)))
            return Redirect("/");

        // Kurulum bitmeden site_name tohum değerindedir ("Hotel Management"); otelin adı platformda verilen tenant adıdır.
        ViewBag.SiteName = SiteBranding.Name(settings, tenant.IsResolved ? tenant.Tenant.Name : null);

        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        return View("~/Views/ComingSoon/Index.cshtml");
    }
}
