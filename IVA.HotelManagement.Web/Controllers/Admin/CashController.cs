using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Heritage kasa (Faz 6.2): seçilen gün (varsayılan bugün) ya da aralıkta yönteme göre tahsilat/iade, satırlar ve Excel.
/// Gün kapama/sayım yoktur; ekran yalnız tahsilat defterini okur. SaaS: ön büro (Staff) açamaz; otelin kendi defteri.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("reports.view")]
[Route("Admin/[controller]")]
public class CashController : Controller
{
    private readonly ICashReportService _cash;
    private readonly IPermissionService _permissionService;
    private readonly ITenantContext _tenant;

    public CashController(ICashReportService cash, IPermissionService permissionService, ITenantContext tenant)
    {
        _cash = cash;
        _permissionService = permissionService;
        _tenant = tenant;
    }

    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin") || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", permission));

    [HttpGet("")]
    public async Task<IActionResult> Index(DateTime? from, DateTime? to)
    {
        var (start, end) = Range(from, to);
        ViewBag.HotelToday = HotelToday();
        ViewBag.CanOpenReservation = await CanAsync("reservations.view");
        ViewBag.CanOpenExpenses = await CanAsync("expenses.view");
        var report = await _cash.GetAsync(start, end);
        return View("~/Views/Admin/Cash/Index.cshtml", report);
    }

    [HttpGet("Excel")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Excel(DateTime? from, DateTime? to)
    {
        var (start, end) = Range(from, to);
        var bytes = await _cash.ExportToExcelAsync(start, end);
        var name = start == end ? $"kasa_{start:yyyyMMdd}.xlsx" : $"kasa_{start:yyyyMMdd}_{end:yyyyMMdd}.xlsx";
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name);
    }

    // Yalnız başlangıç verilirse tek gün; hiçbiri yoksa bugün.
    private DateTime HotelToday() => TenantTimeZone.NowIn(_tenant.IsResolved ? _tenant.Tenant.TimeZoneId : null).Date;

    private (DateTime From, DateTime To) Range(DateTime? from, DateTime? to)
    {
        var start = (from ?? to ?? HotelToday()).Date;
        return CashReportService.Normalize(start, (to ?? start).Date);
    }
}
