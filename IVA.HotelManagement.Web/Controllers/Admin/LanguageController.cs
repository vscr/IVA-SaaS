using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
[IVA.HotelManagement.Web.Middleware.UnavailableInTenantHosting]
public class LanguageController : Controller
{
    private readonly ILanguageService _languageService;

    public LanguageController(ILanguageService languageService)
    {
        _languageService = languageService;
    }

    [HttpGet("")]
    [RequirePermission("languages.view")]
    public async Task<IActionResult> Index()
    {
        var languages = await _languageService.GetAllLanguagesAsync();
        return View("~/Views/Admin/Language/Index.cshtml", languages);
    }

    [HttpGet("Create")]
    [RequirePermission("languages.edit")]
    public IActionResult Create()
    {
        return View("~/Views/Admin/Language/Create.cshtml", new LanguageCreateDto
        {
            IsActive = true,
            DisplayOrder = 10
        });
    }

    [HttpPost("Create")]
    [RequirePermission("languages.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(LanguageCreateDto dto)
    {
        var (success, error) = await _languageService.CreateLanguageAsync(dto);
        if (!success)
        {
            TempData["Error"] = error;
            return View("~/Views/Admin/Language/Create.cshtml", dto);
        }

        TempData["Success"] = $"'{dto.Name}' dili başarıyla eklendi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("Edit/{id}")]
    [RequirePermission("languages.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        var lang = await _languageService.GetLanguageByIdAsync(id);
        if (lang == null) return NotFound();
        return View("~/Views/Admin/Language/Edit.cshtml", lang);
    }

    [HttpPost("Edit/{id}")]
    [RequirePermission("languages.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, LanguageDto dto)
    {
        dto.Id = id;
        var (success, error) = await _languageService.UpdateLanguageAsync(dto);
        if (!success)
        {
            TempData["Error"] = error;
            return View("~/Views/Admin/Language/Edit.cshtml", dto);
        }

        TempData["Success"] = $"'{dto.Name}' dili güncellendi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("Delete/{id}")]
    [RequirePermission("languages.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var (success, error) = await _languageService.DeleteLanguageAsync(id);
        if (!success)
        {
            TempData["Error"] = error;
            return RedirectToAction(nameof(Index));
        }

        TempData["Success"] = "Dil başarıyla silindi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("SetDefault/{id}")]
    [RequirePermission("languages.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetDefault(int id)
    {
        var (success, error) = await _languageService.SetDefaultLanguageAsync(id);
        if (!success)
        {
            TempData["Error"] = error;
            return RedirectToAction(nameof(Index));
        }

        TempData["Success"] = "Varsayılan dil güncellendi.";
        return RedirectToAction(nameof(Index));
    }
}