using System.ComponentModel.DataAnnotations;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Services;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize]
[Route("Admin/Personnel")]
public sealed class PersonnelController(TenantPersonnelService personnel, ITenantContext tenant,
    TenantRequest request, IOptions<TenantHostingOptions> hosting) : Controller
{
    // The platform host and single-tenant compatibility mode have no hotel Owner context.
    private bool IsHotelOwner => hosting.Value.EnableMultiTenantHosting && !request.IsPlatform
        && request.Tenant != null && tenant.IsResolved && request.Tenant.Id == tenant.Tenant.Id
        && tenant.Role == TenantRole.Owner && tenant.UserId != null;

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        if (!IsHotelOwner) return NotFound();
        ViewData["ActiveMenu"] = "Personnel";
        try { return View("~/Views/Admin/Personnel/Index.cshtml", await personnel.ListAsync(ct)); }
        catch (UnauthorizedAccessException) { return NotFound(); }
    }

    [HttpPost("Add"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Add(AddPersonnelForm form, CancellationToken ct)
    {
        if (!IsHotelOwner) return NotFound();
        if (!ModelState.IsValid)
        {
            TempData["Error"] = "Geçerli ad soyad, e-posta ve rol girin.";
            return RedirectToAction(nameof(Index));
        }
        try
        {
            await personnel.AddAsync(tenant.UserId!, form.FullName, form.Email, form.NewPassword,
                form.Role, form.LinkExistingAccount, ct);
            TempData["Success"] = "Personel üyeliği eklendi.";
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("SetRole"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRole(string userId, TenantRole role, CancellationToken ct)
    {
        if (!IsHotelOwner) return NotFound();
        try
        {
            await personnel.SetRoleAsync(tenant.UserId!, userId, role, ct);
            TempData["Success"] = "Personel rolü güncellendi.";
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("SetActive"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetActive(string userId, bool active, CancellationToken ct)
    {
        if (!IsHotelOwner) return NotFound();
        try
        {
            await personnel.SetActiveAsync(tenant.UserId!, userId, active, ct);
            TempData["Success"] = active ? "Personel üyeliği etkinleştirildi." : "Personel üyeliği devre dışı bırakıldı.";
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    // Silme (16.11.2026): yalnız otel sahibi, onaylı form + antiforgery. Kurallar ve hesap kapatma TenantPersonnelService.RemoveAsync'te.
    [HttpPost("Delete"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(string userId, CancellationToken ct)
    {
        if (!IsHotelOwner) return NotFound();
        try
        {
            var removed = await personnel.RemoveAsync(tenant.UserId!, userId, ct);
            TempData["Success"] = $"{removed.FullName} personel listesinden silindi; artık panele giriş yapamaz.";
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }
}

public sealed class AddPersonnelForm
{
    [Required, MaxLength(100)] public string FullName { get; set; } = string.Empty;
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    [DataType(DataType.Password)] public string? NewPassword { get; set; }
    public TenantRole Role { get; set; } = TenantRole.Staff;
    public bool LinkExistingAccount { get; set; }
}
