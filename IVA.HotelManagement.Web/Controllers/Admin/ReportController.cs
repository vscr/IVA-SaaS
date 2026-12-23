using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[RequirePermission("reports.view")]
[Route("Admin/[controller]")]
public class ReportController : Controller
{
    private readonly IReportService _reportService;
    private readonly IRoomService _roomService;
    private readonly ITenantContext _tenant;

    public ReportController(IReportService reportService, IRoomService roomService, ITenantContext tenant)
    {
        _reportService = reportService;
        _roomService = roomService;
        _tenant = tenant;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(int? year, int? roomId)
    {
        if (!ModelState.IsValid || year is < 1 or > 9999)
            return BadRequest("Geçerli bir yıl (1–9999) ve oda seçin.");
        var report = await _reportService.GetReportAsync(year, roomId);

        var rooms = await _roomService.GetAllActiveRoomsAsync();
        ViewBag.Rooms = rooms.Select(r => new SelectListItem
        {
            Value = r.Id.ToString(),
            Text = $"Oda {r.RoomCode}"
        }).ToList();
        // Dönem kısayolları (Bu yıl / Geçen yıl) otelin saat dilimindeki bugüne göre; hesap değişmez, yalnız yıl seçilir.
        ViewBag.HotelYear = TenantTimeZone.NowIn(_tenant.IsResolved ? _tenant.Tenant.TimeZoneId : null).Year;

        return View("~/Views/Admin/Reports/Index.cshtml", report);
    }
}
