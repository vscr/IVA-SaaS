using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Heritage: sezon bazlı iptal/ön ödeme koşulları (her otel kendi sezonlarını ve genel koşulunu yönetir).
// Buradaki değişiklik MEVCUT REZERVASYONLARI ETKİLEMEZ — koşul rezervasyon anında metin olarak dondurulur;
// bu ekranda da yazılı olarak söylenir. Sezon kimlikleri tenant filtresinden geçer: başka otelin sezonu bulunamaz.
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("settings.view")]
[Route("Admin/[controller]")]
public class CancellationPolicyController : Controller
{
    private readonly ICancellationPolicyService _policyService;

    public CancellationPolicyController(ICancellationPolicyService policyService)
    {
        _policyService = policyService;
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index()
    {
        ViewBag.Policies = await _policyService.GetAllAsync();
        ViewBag.General = await _policyService.GetGeneralAsync();

        // "30 gün sonra girişli 2 kişilik bir rezervasyon ne görürdü" önizlemesi.
        var preview = await _policyService.ResolveAsync(DateTime.Today.AddDays(30), 2);
        ViewBag.PreviewToday = preview;
        ViewBag.PreviewText = _policyService.BuildSummaryText(preview);
        return View("~/Views/Admin/CancellationPolicy/Index.cshtml");
    }

    [HttpPost("SaveGeneral")]
    [ValidateAntiForgeryToken]
    [RequirePermission("settings.edit")]
    public async Task<IActionResult> SaveGeneral(CancellationPolicyGeneralDto model)
    {
        await _policyService.SaveGeneralAsync(model);
        TempData["SuccessMessage"] = "Genel koşullar kaydedildi.";
        return Redirect("/Admin/CancellationPolicy");
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("settings.edit")]
    public async Task<IActionResult> Create(CancellationPolicyDto model)
    {
        var (success, error) = await _policyService.CreateAsync(model);

        if (success)
            TempData["SuccessMessage"] = $"\"{model.Name.Trim()}\" sezonu eklendi.";
        else
            TempData["ErrorMessage"] = error;

        return Redirect("/Admin/CancellationPolicy");
    }

    [HttpPost("Update/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("settings.edit")]
    public async Task<IActionResult> Update([FromRoute] int id, CancellationPolicyDto model)
    {
        model.Id = id;
        var (success, error) = await _policyService.UpdateAsync(model);

        if (success)
            TempData["SuccessMessage"] = $"\"{model.Name?.Trim()}\" sezonu kaydedildi.";
        else
            TempData["ErrorMessage"] = error;

        return Redirect("/Admin/CancellationPolicy");
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("settings.edit")]
    public async Task<IActionResult> Delete([FromRoute] int id)
    {
        if (await _policyService.DeleteAsync(id))
            TempData["SuccessMessage"] = "Sezon silindi. Mevcut rezervasyonların koşulu değişmedi.";
        else
            TempData["ErrorMessage"] = "Sezon bulunamadı.";
        return Redirect("/Admin/CancellationPolicy");
    }

    // Misafir tarafındaki önizleme ayrı bir uç noktaya gerek duymaz: koşul, rezervasyon formunun zaten çağırdığı
    // /Reservation/CheckAvailability ve CheckMultiRoom yanıtlarına eklendi (hız sınırlı, tarih/kişi/oda bağlamlı).
}
