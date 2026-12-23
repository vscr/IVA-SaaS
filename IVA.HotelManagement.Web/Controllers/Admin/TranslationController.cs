using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class TranslationController : Controller
{
    private readonly ITranslationService _translationService;
    private readonly ILanguageService _languageService;

    public TranslationController(ITranslationService translationService, ILanguageService languageService)
    {
        _translationService = translationService;
        _languageService = languageService;
    }

    [HttpGet("")]
    [RequirePermission("translations.view")]
    public async Task<IActionResult> Index(string? section, string? search, string? status, string? lang)
    {
        var model = await _translationService.GetTranslationManagementAsync(section, search, status, lang);
        return View("~/Views/Admin/Translation/Index.cshtml", model);
    }

    // === AJAX: Tek çeviri kaydet ===
    [HttpPost("SaveInline")]
    [RequirePermission("translations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveInline([FromBody] InlineSaveRequest request)
    {
        if (string.IsNullOrEmpty(request.Key) || string.IsNullOrEmpty(request.LangCode))
            return Json(new { success = false, error = "Eksik parametre." });

        var lang = await _languageService.GetLanguageByCodeAsync(request.LangCode);
        if (lang == null)
            return Json(new { success = false, error = "Dil bulunamadı." });

        var (success, error) = await _translationService.SaveTranslationAsync(
            lang.Id, request.Key, request.Value ?? "", request.Section ?? "common");

        return Json(new { success, error });
    }

    // === Yeni Key Ekle ===
    [HttpPost("AddKey")]
    [RequirePermission("translations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddKey(string key, string section)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            TempData["Error"] = "Anahtar boş olamaz.";
            return RedirectToAction(nameof(Index));
        }

        var (success, error) = await _translationService.AddKeyAsync(key, section);
        if (!success)
            TempData["Error"] = error;
        else
            TempData["Success"] = $"'{key}' anahtarı eklendi.";

        return RedirectToAction(nameof(Index), new { section });
    }

    // === Key Sil ===
    [HttpPost("DeleteKey")]
    [RequirePermission("translations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteKey(string key)
    {
        var (success, error) = await _translationService.DeleteTranslationKeyAsync(key);
        if (!success)
            TempData["Error"] = error;
        else
            TempData["Success"] = $"'{key}' anahtarı ve tüm çevirileri silindi.";

        return RedirectToAction(nameof(Index));
    }

    // === Excel Export ===
    [HttpGet("Export")]
    [RequirePermission("translations.view")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Export(string? section)
    {
        var bytes = await _translationService.ExportToExcelAsync(section);
        var fileName = string.IsNullOrEmpty(section)
            ? "translations_all.xlsx"
            : $"translations_{section}.xlsx";

        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
    }

    // === Excel Import ===
    [HttpPost("Import")]
    [RequirePermission("translations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Import(IFormFile file)
    {
        if (file == null || file.Length == 0)
        {
            TempData["Error"] = "Dosya seçilmedi.";
            return RedirectToAction(nameof(Index));
        }

        if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            TempData["Error"] = "Sadece .xlsx dosyaları desteklenir.";
            return RedirectToAction(nameof(Index));
        }

        using var stream = file.OpenReadStream();
        var result = await _translationService.ImportFromExcelAsync(stream);

        if (result.Errors > 0)
            TempData["Error"] = $"Import tamamlandı ancak {result.Errors} hata oluştu. {string.Join("; ", result.ErrorMessages.Take(3))}";
        else
            TempData["Success"] = $"Import başarılı! {result.Added} eklendi, {result.Updated} güncellendi, {result.Skipped} atlandı.";

        return RedirectToAction(nameof(Index));
    }

    // === Request DTO ===
    public class InlineSaveRequest
    {
        public string Key { get; set; } = "";
        public string LangCode { get; set; } = "";
        public string? Value { get; set; }
        public string? Section { get; set; }
    }
}
