using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

public class RobotsController : Controller
{
    private readonly ISiteSettingService _siteSettingService;
    private readonly ITenantSiteAddress _siteAddress;

    public RobotsController(ISiteSettingService siteSettingService, ITenantSiteAddress siteAddress)
    {
        _siteSettingService = siteSettingService;
        _siteAddress = siteAddress;
    }

    [HttpGet("/robots.txt")]
    [ResponseCache(Duration = 3600)]
    public async Task<IActionResult> Index()
    {
        var settings = await _siteSettingService.GetAllAsync();
        // Sitemap bağlantısı platformdaki otel adresiyle (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi").
        var baseUrl = await _siteAddress.BaseUrlOrRequestAsync(Request);

        var disallowSetup = settings.GetValueOrDefault("setup_completed") != "true";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("User-agent: *");
        sb.AppendLine("Allow: /");
        sb.AppendLine();
        sb.AppendLine("# Admin and auth pages must not be indexed");
        sb.AppendLine("Disallow: /Admin/");
        sb.AppendLine("Disallow: /Account/");
        sb.AppendLine("Disallow: /Agency/");
        if (disallowSetup)
        {
            sb.AppendLine("Disallow: /Setup/");
        }
        sb.AppendLine();
        sb.AppendLine($"Sitemap: {baseUrl}/sitemap.xml");

        return Content(sb.ToString(), "text/plain", System.Text.Encoding.UTF8);
    }
}
