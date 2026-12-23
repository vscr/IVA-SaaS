using System.Security;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

public class SitemapController : Controller
{
    private readonly IRoomService _roomService;
    private readonly ISiteSettingService _siteSettingService;
    private readonly ILanguageService _languageService;
    private readonly IPageService _pageService;
    private readonly ITenantSiteAddress _siteAddress;

    public SitemapController(
        IRoomService roomService,
        ISiteSettingService siteSettingService,
        ILanguageService languageService,
        IPageService pageService,
        ITenantSiteAddress siteAddress)
    {
        _siteAddress = siteAddress;
        _roomService = roomService;
        _siteSettingService = siteSettingService;
        _languageService = languageService;
        _pageService = pageService;
    }

    [HttpGet("/sitemap.xml")]
    [ResponseCache(Duration = 3600)]
    public async Task<IActionResult> Index()
    {
        var settings = await _siteSettingService.GetAllAsync();
        // Kök adres platformdaki otel adresidir (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi").
        var baseUrl = await _siteAddress.BaseUrlOrRequestAsync(Request);
        var activeLanguages = await _languageService.GetActiveLanguagesAsync();

        if (!activeLanguages.Any(l => l.Code.Equals("tr", StringComparison.OrdinalIgnoreCase)))
        {
            activeLanguages.Insert(0, new LanguageDto
            {
                Code = "tr",
                Name = "Türkçe",
                NativeName = "Türkçe",
                IsDefault = true,
                IsActive = true,
                DisplayOrder = 0
            });
        }

        activeLanguages = activeLanguages
            .OrderByDescending(l => l.Code.Equals("tr", StringComparison.OrdinalIgnoreCase))
            .ThenBy(l => l.DisplayOrder)
            .ToList();

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
        var rooms = await _roomService.GetAllActiveRoomsAsync();

        var staticPages = new List<(string Path, string Changefreq, string Priority)>
        {
            ("/", "weekly", "1.0"),
            ("/Room", "weekly", "0.9"),
            ("/Reservation/Create", "monthly", "0.8"),
            ("/iletisim", "monthly", "0.6")
        };

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\"");
        sb.AppendLine("        xmlns:xhtml=\"http://www.w3.org/1999/xhtml\">");

        foreach (var page in staticPages)
        {
            AppendLocalizedUrlSet(sb, baseUrl, page.Path, page.Changefreq, page.Priority, today, activeLanguages);
        }

        foreach (var room in rooms)
        {
            AppendLocalizedUrlSet(sb, baseUrl, $"/Room/Details/{room.Id}", "weekly", "0.85", today, activeLanguages);
        }

        foreach (var slug in await _pageService.GetPublishedSlugsAsync())
        {
            AppendLocalizedUrlSet(sb, baseUrl, $"/{slug}", "monthly", "0.6", today, activeLanguages);
        }

        sb.AppendLine("</urlset>");

        return Content(sb.ToString(), "application/xml", System.Text.Encoding.UTF8);
    }

    private static void AppendLocalizedUrlSet(
        System.Text.StringBuilder sb,
        string baseUrl,
        string path,
        string changefreq,
        string priority,
        string lastmod,
        IReadOnlyList<LanguageDto> languages)
    {
        foreach (var lang in languages)
        {
            sb.AppendLine("  <url>");
            sb.AppendLine($"    <loc>{Xml(LocalizedUrl(baseUrl, path, lang.Code))}</loc>");
            sb.AppendLine($"    <lastmod>{lastmod}</lastmod>");
            sb.AppendLine($"    <changefreq>{changefreq}</changefreq>");
            sb.AppendLine($"    <priority>{priority}</priority>");

            foreach (var alt in languages)
            {
                sb.AppendLine($"    <xhtml:link rel=\"alternate\" hreflang=\"{Xml(alt.Code)}\" href=\"{Xml(LocalizedUrl(baseUrl, path, alt.Code))}\"/>");
            }

            sb.AppendLine($"    <xhtml:link rel=\"alternate\" hreflang=\"x-default\" href=\"{Xml(LocalizedUrl(baseUrl, path, "tr"))}\"/>");
            sb.AppendLine("  </url>");
        }
    }

    private static string LocalizedUrl(string baseUrl, string path, string languageCode)
    {
        path = NormalizePath(path);

        if (languageCode.Equals("tr", StringComparison.OrdinalIgnoreCase))
            return baseUrl + path;

        return baseUrl + "/" + languageCode.ToLowerInvariant() + (path == "/" ? string.Empty : path);
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static string Xml(string value) => SecurityElement.Escape(value) ?? value;
}
