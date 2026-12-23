using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

// Heritage misafir profili (Faz 6.8b). Misafir ayrı kayıt değildir (GuestKey: telefon, yoksa e-posta); profil adresi misafirin
// bir rezervasyon numarasıyla kurulur — telefon/e-posta adrese yazılmaz. Rezervasyonları görebilen yönetici/müdür görür,
// düzenleyebilen not/kara liste girer. SaaS: ön büro (Staff) bu ekranı açamaz; veriler otelin kendi kayıtlarıdır.
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("reservations.view")]
[Route("Admin/[controller]")]
public class GuestController : Controller
{
    private readonly IGuestProfileService _guests;
    private readonly IPermissionService _permissions;
    private readonly UserManager<ApplicationUser> _userManager;

    public GuestController(IGuestProfileService guests, IPermissionService permissions, UserManager<ApplicationUser> userManager)
    {
        _guests = guests;
        _permissions = permissions;
        _userManager = userManager;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(string? q = null, string? filter = null, int page = 1)
    {
        ViewData["ActiveMenu"] = "Guests";
        filter = KnownFilter(filter);
        ViewBag.Search = q;
        ViewBag.Filter = filter;
        return View("~/Views/Admin/Guests/Index.cshtml",
            await _guests.ListAsync(new GuestListQuery { Search = q, Filter = filter, Page = page }));
    }

    [HttpGet("{id:int}")]
    public async Task<IActionResult> Profile(int id)
    {
        var profile = await _guests.GetByReservationAsync(id);
        if (profile == null) return NotFound();
        ViewData["ActiveMenu"] = "Guests";
        ViewBag.CanEdit = await CanAsync("reservations.edit");
        return View("~/Views/Admin/Guests/Profile.cshtml", profile);
    }

    /// <summary>Not ve kara liste. <paramref name="returnTo"/> = "detail" ise rezervasyon detayına döner (yalnız bilinen değer).</summary>
    [HttpPost("Save/{id:int}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> Save(int id, string? note, bool isBlacklisted = false, string? returnTo = null)
    {
        var (success, error) = await _guests.SaveAsync(id, note, isBlacklisted, await ActorNameAsync());
        if (success) TempData["SuccessMessage"] = "Misafir notu kaydedildi.";
        else TempData["ErrorMessage"] = error;
        return returnTo == "detail"
            ? Redirect($"/Admin/ReservationManagement/Detail/{id}#misafir")
            : Redirect($"/Admin/Guest/{id}");
    }

    /// <summary>Panel rezervasyon formu: yazılan telefon/e-posta tanınan (ya da kara listedeki) bir misafire mi ait?
    /// POST: telefon/e-posta adrese (ve sunucu günlüğüne) yazılmasın.</summary>
    [HttpPost("Lookup")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Lookup(string? phone, string? email, int? excludeId)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await _guests.LookupAsync(phone, email, excludeId);
        return Json(new
        {
            found = result.Found,
            blacklisted = result.IsBlacklisted,
            note = result.Note,
            stays = result.StayCount,
            name = result.GuestName,
            profileUrl = result.Found ? $"/Admin/Guest/{result.ReservationId}" : null
        });
    }

    private static string? KnownFilter(string? filter) =>
        filter is "returning" or "blacklist" or "note" ? filter : null;

    /// <summary>Liste adresi; yalnız bilinen değerler.</summary>
    public static string ListUrl(string? q, string? filter, int page)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(q)) query.Add("q=" + Uri.EscapeDataString(q.Trim()));
        if (KnownFilter(filter) is { } f) query.Add("filter=" + f);
        if (page > 1) query.Add("page=" + page);
        return "/Admin/Guest" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
    }

    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin") || (User.IsInRole("Manager") && await _permissions.HasPermissionAsync("Manager", permission));

    private async Task<string?> ActorNameAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        return !string.IsNullOrWhiteSpace(user?.FullName) ? user.FullName.Trim() : User.Identity?.Name;
    }
}
