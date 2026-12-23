using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Heritage SEO Kontrol paneli (SeoCheckService + "SEO / Google Ayarları" kartı; tasarım SEO dilimi). Kontroller otelin ayarlarından
/// ve aktif odalarından hesaplanır; kart <c>SiteSettings/UpdateSeoSettings</c>'e gönderir ve bu ekrana döner.
/// SaaS farkları: izin <c>settings.view</c> (hedefte ayrı <c>seo.view</c> yok); işletme adı <c>business_name</c> ya da şirket unvanı;
/// logo kontrolü gerçek (logo, hero ya da paylaşım görseli); bağlantılar Site Ayarları'nın ilgili sekmesine.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
[Route("Admin/Seo")]
public class SeoController : Controller
{
    private readonly ISiteSettingService _settings;
    private readonly IRoomService _rooms;
    private readonly ILanguageService _languages;
    private readonly ITenantSiteAddress _siteAddress;

    public SeoController(ISiteSettingService settings, IRoomService rooms, ILanguageService languages, ITenantSiteAddress siteAddress)
    {
        _settings = settings;
        _rooms = rooms;
        _languages = languages;
        _siteAddress = siteAddress;
    }

    // Menü yeniden gruplaması (06.11.2026): eski Genel sekmesi bölündü; her kontrol kendi ekranına bağlanır.
    private const string TabIdentity = AdminMenu.LegacyPropertyIdentityUrl; // Otel adı: Ana Sayfa ve Marka (Tesis Kimliği kaldırıldı).
    private const string TabBrand = "/Admin/Branding";
    private const string TabContact = "/Admin/Contact";
    private const string SeoCard = "/Admin/Seo#seoSettings";

    [HttpGet("")]
    [RequirePermission("settings.view")]
    public async Task<IActionResult> Index()
    {
        ViewData["ActiveMenu"] = "Seo";
        var settings = await _settings.GetAllAsync();
        ViewBag.Settings = settings;
        ViewBag.CanEdit = User.IsInRole("Admin")
            || HttpContext.RequestServices.GetService(typeof(IPermissionService)) is IPermissionService permissions
               && await permissions.HasPermissionAsync("Manager", "settings.edit");
        return View("~/Views/Admin/Seo/Index.cshtml", await BuildStatusAsync(settings));
    }

    private async Task<SeoStatusDto> BuildStatusAsync(IReadOnlyDictionary<string, string?> s)
    {
        string V(string k) => (s.GetValueOrDefault(k) ?? string.Empty).Trim();

        // Site adresi platformda otel için tanımlıdır (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); otel yöneticisi değiştiremez, burada yalnız gösterilir.
        var baseUrl = (await _siteAddress.GetBaseUrlAsync(HttpContext?.RequestAborted ?? default) ?? string.Empty).TrimEnd('/');
        var hasBaseUrl = Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp);
        var isHttps = hasBaseUrl && parsed!.Scheme == Uri.UriSchemeHttps;
        // Adres yoksa örnek adres gösterilir; gerçek bir otelin adresi koda gömülmez (Heritage).
        var displayBase = hasBaseUrl ? baseUrl : "https://otelinizinadresi.com";

        var langs = await _languages.GetActiveLanguagesAsync();
        var langCodes = string.Join(", ", langs.Select(l => l.Code));

        var dto = new SeoStatusDto
        {
            SiteBaseUrl = displayBase,
            SitemapUrl = $"{displayBase}/sitemap.xml",
            RobotsUrl = $"{displayBase}/robots.txt",
            ActiveLanguages = string.IsNullOrWhiteSpace(langCodes) ? "tr" : langCodes
        };

        dto.Groups.Add(new SeoGroup
        {
            Title = "Teknik SEO",
            Icon = "bi-code-slash",
            Description = "Domain, sitemap, robots ve dil altyapısı.",
            Checks =
            {
                new SeoCheck
                {
                    Title = "Site adresi tanımlı",
                    Description = "Canonical, sitemap, robots.txt, e-posta ve takvim bağlantıları platformda otel için tanımlı adresten üretilir. Adres değişikliği için IVA destek ile iletişime geçin.",
                    Ok = hasBaseUrl
                },
                new SeoCheck
                {
                    Title = "HTTPS kullanılıyor",
                    Description = "Production ortamında site adresi https:// ile başlamalıdır (platform adresi canlıda her zaman https).",
                    Ok = isHttps
                },
                new SeoCheck
                {
                    Title = "Sitemap hazır",
                    Description = "Arama motorlarının sayfaları bulması için /sitemap.xml yayında ve dinamik üretiliyor.",
                    Ok = hasBaseUrl, ActionLabel = "Sitemap'i Aç", ActionUrl = dto.SitemapUrl, IsExternal = true
                },
                new SeoCheck
                {
                    Title = "Robots.txt hazır",
                    Description = "Tarayıcılara sitemap ve tarama kuralları /robots.txt üzerinden bildirilir.",
                    Ok = true, ActionLabel = "Robots'u Aç", ActionUrl = dto.RobotsUrl, IsExternal = true
                }
            }
        });

        var hasImage = !string.IsNullOrWhiteSpace(V("logo_url")) || !string.IsNullOrWhiteSpace(V("og_image_url"))
            || IVA.HotelManagement.Core.Helpers.HeroSlides.FromSettings(s).Count > 0;
        dto.Groups.Add(new SeoGroup
        {
            Title = "İçerik ve Google'a verilen tesis bilgileri",
            Icon = "bi-diagram-3",
            Description = "İşletme, iletişim, oda içeriği ve görsel bilgileri.",
            Checks =
            {
                new SeoCheck
                {
                    Title = "İşletme adı girildi",
                    Description = "JSON-LD, title ve sosyal medya önizlemelerinde kullanılır.",
                    Ok = !string.IsNullOrWhiteSpace(V("business_name")) || !string.IsNullOrWhiteSpace(V("legal_company_title")),
                    ActionLabel = "Otel Adı ve Tanıtım", ActionUrl = TabIdentity
                },
                new SeoCheck
                {
                    Title = "Meta açıklama girildi",
                    Description = "Ana sayfa ve genel sayfalar için varsayılan meta description gerekir.",
                    Ok = !string.IsNullOrWhiteSpace(V("meta_description_tr")),
                    ActionLabel = "SEO Ayarları", ActionUrl = SeoCard
                },
                new SeoCheck
                {
                    Title = "Adres / telefon / e-posta girildi",
                    Description = "Yerel arama ve Google'a verilen iletişim bilgileri için gereklidir.",
                    Ok = !string.IsNullOrWhiteSpace(V("contact_address")) && !string.IsNullOrWhiteSpace(V("contact_phone"))
                        && !string.IsNullOrWhiteSpace(V("contact_email")),
                    ActionLabel = "İletişim ve Sosyal Bağlantılar", ActionUrl = TabContact
                },
                new SeoCheck
                {
                    Title = "Logo tanımlı",
                    Description = "Google'a verilen tesis bilgilerinde ve sosyal paylaşım görselinde kullanılır.",
                    Ok = hasImage, ActionLabel = "Ana Sayfa ve Marka", ActionUrl = TabBrand
                }
            }
        });

        dto.Groups.Add(new SeoGroup
        {
            Title = "Google & İndeksleme",
            Icon = "bi-google",
            Description = "Analytics, Search Console ve indeksleme sinyalleri.",
            Checks =
            {
                new SeoCheck
                {
                    Title = "Google Analytics ID girildi",
                    Description = "GA4 Measurement ID örneği: G-XXXXXXXXXX. Trafik ölçümü için önerilir.",
                    Ok = !string.IsNullOrWhiteSpace(V("google_analytics_id")),
                    ActionLabel = "SEO Ayarları", ActionUrl = SeoCard
                },
                new SeoCheck
                {
                    Title = "Search Console doğrulaması",
                    Description = "HTML meta doğrulama kodu girilirse siteye eklenir. Doğrulama Google tarafında yapılır.",
                    Ok = !string.IsNullOrWhiteSpace(V("google_site_verification")), ManualNote = true,
                    ActionLabel = "SEO Ayarları", ActionUrl = SeoCard
                },
                new SeoCheck
                {
                    Title = "Sitemap Google'a gönderilmeye hazır",
                    Description = "Site adresi doğruysa yayındaki sitemap URL'i hazırdır; Search Console'da manuel gönderilir.",
                    Ok = hasBaseUrl && isHttps, ActionLabel = "Sitemap'i Aç", ActionUrl = dto.SitemapUrl, IsExternal = true
                }
            }
        });

        dto.RoomIssues = (await _rooms.GetAllRoomsAsync())
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomCode)
            .Select(r => new SeoRoomIssue
            {
                RoomId = r.Id,
                RoomCode = r.RoomCode,
                RoomName = r.Name,
                DescriptionMissing = string.IsNullOrWhiteSpace(r.Description),
                ImageMissing = string.IsNullOrWhiteSpace(r.ImageUrl) && !(r.Images?.Any(i => !string.IsNullOrWhiteSpace(i.FilePath)) ?? false)
            })
            .ToList();
        return dto;
    }
}
