using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using IVA.HotelManagement.Web.Tenancy;

namespace IVA.HotelManagement.Web.Controllers;

// Platform konsolu: tanıtım sitesinden gelen iletişim talepleri ("İletişim talepleri" ekranı). Yalnız platform sahibi ve platform host'u.
[Authorize, PlatformOwner]
[Route("Platform/Leads")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformLeadsController(PlatformLeadService leads, IOptions<TenantHostingOptions> hosting, TenantRequest request) : Controller
{
    // Talepler platform genelidir; tek otel kurulumunda (otel kapsamı açık) bu ekran yoktur.
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        if (!hosting.Value.EnableMultiTenantHosting || !request.IsPlatform) context.Result = NotFound();
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? status, string? q, int page = 1, CancellationToken ct = default)
    {
        var filter = ParseStatus(status);
        var result = await leads.ListAsync(filter, q, page, ct);
        return View("~/Views/Platform/Leads.cshtml", new Models.PlatformLeadsViewModel
        { Status = filter, Query = q?.Trim(), Page = result });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id, CancellationToken ct)
    {
        var lead = await leads.GetAsync(id, ct);
        return lead == null ? NotFound() : View("~/Views/Platform/LeadDetail.cshtml", lead);
    }

    [HttpPost("{id:guid}/Status"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Status(Guid id, string? status, CancellationToken ct)
    {
        var target = ParseStatus(status);
        if (target == null) { TempData["PlatformError"] = "Geçerli bir durum seçin."; return RedirectToAction(nameof(Detail), new { id }); }
        if (!await leads.SetStatusAsync(id, target.Value, ActorId, ct)) return NotFound();
        TempData["PlatformMessage"] = $"Durum \"{StatusName(target.Value)}\" olarak kaydedildi.";
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost("{id:guid}/Note"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Note(Guid id, string? note, CancellationToken ct)
    {
        try
        {
            if (!await leads.AddNoteAsync(id, note, ActorId, ct)) return NotFound();
            TempData["PlatformMessage"] = "Not eklendi.";
        }
        catch (ArgumentException ex) { TempData["PlatformError"] = ex.Message; }
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost("{id:guid}/Delete"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id, string? confirm, CancellationToken ct)
    {
        // Tarayıcı onayına ek olarak formdaki onay alanı: yanlışlıkla gönderilen istek kaydı silmez.
        if (confirm != "yes") { TempData["PlatformError"] = "Silme onaylanmadı."; return RedirectToAction(nameof(Detail), new { id }); }
        if (!await leads.DeleteAsync(id, ct)) return NotFound();
        TempData["PlatformMessage"] = "Kayıt kalıcı olarak silindi.";
        return RedirectToAction(nameof(Index));
    }

    private string ActorId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

    internal static PlatformLeadStatus? ParseStatus(string? value) =>
        Enum.TryParse<PlatformLeadStatus>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _)
            ? parsed : null;

    public static string StatusName(PlatformLeadStatus status) => status switch
    {
        PlatformLeadStatus.New => "Yeni",
        PlatformLeadStatus.Contacted => "Görüşüldü",
        PlatformLeadStatus.Closed => "Sonuçlandı",
        _ => "Geçersiz"
    };

    public static string StatusClass(PlatformLeadStatus status) => status switch
    {
        PlatformLeadStatus.New => "warn",
        PlatformLeadStatus.Contacted => "brand",
        PlatformLeadStatus.Closed => "ok",
        _ => "muted"
    };
}
