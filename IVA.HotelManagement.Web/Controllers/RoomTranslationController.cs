using Microsoft.Extensions.DependencyInjection;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class RoomTranslationController : Controller
{
    private readonly ApplicationDbContext _context;
    private readonly ILanguageService _languageService;

    public RoomTranslationController(ApplicationDbContext context, ILanguageService languageService)
    {
        _context = context;
        _languageService = languageService;
    }

    // GET: /Admin/RoomTranslation
    [HttpGet("")]
    [RequirePermission("roomtranslations.view")]
    public async Task<IActionResult> Index()
    {
        var rooms = await _context.Rooms
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomCode)
            .ToListAsync();

        var languages = await _languageService.GetActiveLanguagesAsync();

        var translations = await _context.RoomTranslations
            .Include(rt => rt.Language)
            .ToListAsync();

        ViewBag.Languages = languages;
        ViewBag.Translations = translations;
        // Heritage T3e: "Bu dil ne kadar hazır?" göstergesi (Bugün ekranının dil eksikleri kartıyla aynı hesap). SaaS farkı:
        // diller platformda yönetilir ve otel pasif dili açamaz; Heritage'daki gibi pasif diller burada listelenmez.
        if (HttpContext?.RequestServices?.GetService<ITranslationCoverageService>() is { } coverage)
            ViewBag.Coverage = await coverage.GetCoverageAsync();
        // Yalnız görünüm: düzenleme izni yoksa alanlar salt okunur, Kaydet gizli. Save yine sunucuda [RequirePermission] ile denetlenir.
        ViewBag.CanEdit = User.IsInRole("Admin")
            || (User.IsInRole("Manager") && HttpContext?.RequestServices?.GetService<IPermissionService>() is { } permissions
                && await permissions.HasPermissionAsync("Manager", "roomtranslations.edit"));

        return View("~/Views/Admin/RoomTranslation/Index.cshtml", rooms);
    }

    // POST: /Admin/RoomTranslation/Save (AJAX)
    [HttpPost("Save")]
    [ValidateAntiForgeryToken]
    [RequirePermission("roomtranslations.edit")]
    public async Task<IActionResult> Save([FromBody] RoomTranslationSaveRequest request)
    {
        if (string.IsNullOrEmpty(request.LangCode) || request.RoomId <= 0)
            return Json(new { success = false, error = "Eksik parametre." });

        var lang = await _context.Languages.FirstOrDefaultAsync(l => l.Code == request.LangCode);
        if (lang == null)
            return Json(new { success = false, error = "Dil bulunamadı." });
        if (!await _context.Rooms.AnyAsync(r => r.Id == request.RoomId))
            return Json(new { success = false, error = "Oda bulunamadı." });
        if (request.Name?.Trim().Length > 100 || request.Description?.Length > 4000)
            return Json(new { success = false, error = "Oda adı en fazla 100, açıklama en fazla 4000 karakter olmalıdır." });
        if (request.BedLayout?.Trim().Length > 200 || request.ViewDescription?.Trim().Length > 200)
            return Json(new { success = false, error = "Yatak düzeni ve manzara en fazla 200 karakter olabilir." });

        var existing = await _context.RoomTranslations
            .FirstOrDefaultAsync(rt => rt.RoomId == request.RoomId && rt.LanguageId == lang.Id);

        if (existing != null)
        {
            existing.Name = request.Name?.Trim() ?? "";
            existing.Description = request.Description?.Trim();
            existing.BedLayout = request.BedLayout?.Trim();
            existing.ViewDescription = request.ViewDescription?.Trim();
            existing.UpdatedAt = DateTime.UtcNow;
        }
        else
        {
            _context.RoomTranslations.Add(new RoomTranslation
            {
                RoomId = request.RoomId,
                LanguageId = lang.Id,
                Name = request.Name?.Trim() ?? "",
                Description = request.Description?.Trim(),
                BedLayout = request.BedLayout?.Trim(),
                ViewDescription = request.ViewDescription?.Trim(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        await _context.SaveChangesAsync();
        return Json(new { success = true });
    }

    public class RoomTranslationSaveRequest
    {
        public int RoomId { get; set; }
        public string LangCode { get; set; } = "";
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? BedLayout { get; set; }
        public string? ViewDescription { get; set; }
    }
}
