using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class FeatureCatalogController : Controller
{
    private readonly IFeatureCatalogService _catalog;

    public FeatureCatalogController(IFeatureCatalogService catalog) => _catalog = catalog;

    [HttpGet("")]
    [HttpGet("Index")]
    [RequirePermission("features.view")]
    public async Task<IActionResult> Index()
    {
        ViewData["ActiveMenu"] = "FeatureCatalog";
        var all = await _catalog.GetAllAsync();
        return View("~/Views/Admin/FeatureCatalog/Index.cshtml", all);
    }

    [HttpGet("Create")]
    [RequirePermission("features.edit")]
    public IActionResult Create(FeatureKind kind = FeatureKind.Amenity)
    {
        ViewData["ActiveMenu"] = "FeatureCatalog";
        ViewBag.Kind = kind;
        return View("~/Views/Admin/FeatureCatalog/Create.cshtml");
    }

    [HttpPost("Create")]
    [RequirePermission("features.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(FeatureKind kind, string? iconClass,
        string? nameTr, string? nameEn, string? nameAr)
    {
        ViewData["ActiveMenu"] = "FeatureCatalog";

        if (string.IsNullOrWhiteSpace(iconClass))
            ModelState.AddModelError("iconClass", "İkon zorunludur.");
        if (string.IsNullOrWhiteSpace(nameTr))
            ModelState.AddModelError("nameTr", "Türkçe isim zorunludur.");

        if (!ModelState.IsValid)
        {
            ViewBag.Kind = kind;
            ViewBag.IconClass = iconClass;
            ViewBag.NameTr = nameTr; ViewBag.NameEn = nameEn; ViewBag.NameAr = nameAr;
            return View("~/Views/Admin/FeatureCatalog/Create.cshtml");
        }

        var translations = new Dictionary<string, string>
        {
            { "tr", nameTr ?? "" }, { "en", nameEn ?? "" }, { "ar", nameAr ?? "" }
        };
        await _catalog.CreateAsync(kind, iconClass!.Trim(), translations);
        TempData["Success"] = "Havuza eklendi.";
        return RedirectToAction("Index");
    }

    [HttpGet("Edit/{id:int}")]
    [RequirePermission("features.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        ViewData["ActiveMenu"] = "FeatureCatalog";
        var feature = await _catalog.GetByIdAsync(id);
        if (feature is null) return NotFound();

        ViewBag.NameTr = feature.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name ?? "";
        ViewBag.NameEn = feature.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? "";
        ViewBag.NameAr = feature.Translations.FirstOrDefault(t => t.LanguageCode == "ar")?.Name ?? "";
        return View("~/Views/Admin/FeatureCatalog/Edit.cshtml", feature);
    }

    [HttpPost("Edit/{id:int}")]
    [RequirePermission("features.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, string? iconClass, bool isActive,
        string? nameTr, string? nameEn, string? nameAr)
    {
        ViewData["ActiveMenu"] = "FeatureCatalog";

        if (string.IsNullOrWhiteSpace(iconClass))
            ModelState.AddModelError("iconClass", "İkon zorunludur.");
        if (string.IsNullOrWhiteSpace(nameTr))
            ModelState.AddModelError("nameTr", "Türkçe isim zorunludur.");

        if (!ModelState.IsValid)
        {
            var feature = await _catalog.GetByIdAsync(id);
            if (feature is null) return NotFound();
            ViewBag.NameTr = nameTr; ViewBag.NameEn = nameEn; ViewBag.NameAr = nameAr;
            return View("~/Views/Admin/FeatureCatalog/Edit.cshtml", feature);
        }

        var translations = new Dictionary<string, string>
        {
            { "tr", nameTr ?? "" }, { "en", nameEn ?? "" }, { "ar", nameAr ?? "" }
        };
        await _catalog.UpdateAsync(id, iconClass!.Trim(), isActive, translations);
        TempData["Success"] = $"\"{nameTr!.Trim()}\" özelliği güncellendi.";
        return RedirectToAction("Index");
    }

    [HttpPost("Delete/{id:int}")]
    [RequirePermission("features.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var (success, error) = await _catalog.DeleteAsync(id);
        TempData[success ? "Success" : "Error"] = success ? "Havuzdan silindi." : error;
        return RedirectToAction("Index");
    }
}