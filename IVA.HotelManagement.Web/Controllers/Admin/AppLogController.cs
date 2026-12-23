using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[RequirePermission("logs.view")]
[Route("Admin/[controller]")]
[IVA.HotelManagement.Web.Middleware.UnavailableInTenantHosting]
public class AppLogController : Controller
{
    private readonly IAppLogService _logService;
    private readonly IConfiguration _configuration;

    public AppLogController(IAppLogService logService, IConfiguration configuration)
    {
        _logService = logService;
        _configuration = configuration;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index(AppLogFilterDto filter)
    {
        ViewData["ActiveMenu"] = "AppLogs";

        ViewBag.Filter = filter;
        // The SQL Server log sink was removed (PostgreSQL); AppLogs is no longer written by the app.
        ViewBag.SqlLoggingEnabled = false;

        if (ViewBag.SqlLoggingEnabled != true)
        {
            ViewBag.Levels = new List<string> { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
            return View("~/Views/Admin/AppLog/Index.cshtml", EmptyResult(filter));
        }

        try
        {
            var result = await _logService.GetFilteredAsync(filter);
            ViewBag.Levels = await _logService.GetDistinctLevelsAsync();
            return View("~/Views/Admin/AppLog/Index.cshtml", result);
        }
        catch
        {
            ViewBag.LogLoadError = "Log tablosuna erişilemedi. SQL log altyapısı yeniden başlatılıyor olabilir.";
            ViewBag.Levels = new List<string> { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
            return View("~/Views/Admin/AppLog/Index.cshtml", EmptyResult(filter));
        }

    }

    private static PagedResult<AppLogListDto> EmptyResult(AppLogFilterDto filter)
    {
        return new PagedResult<AppLogListDto>
        {
            Items = new List<AppLogListDto>(),
            TotalCount = 0,
            Page = Math.Max(1, filter.Page),
            PageSize = filter.PageSize is < 10 or > 500 ? 50 : filter.PageSize
        };
    }

    [HttpPost("Delete/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, [FromQuery] AppLogFilterDto filter)
    {
        var (success, error) = await _logService.DeleteAsync(id);

        if (success)
            TempData["SuccessMessage"] = "Log kaydı silindi.";
        else
            TempData["ErrorMessage"] = error;

        return RedirectToAction(nameof(Index), filter);
    }

    [HttpPost("DeleteSelected")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteSelected(List<int> ids, [FromQuery] AppLogFilterDto filter)
    {
        var (success, error, count) = await _logService.DeleteManyAsync(ids);

        if (success)
            TempData["SuccessMessage"] = $"{count} log kaydı silindi.";
        else
            TempData["ErrorMessage"] = error;

        return RedirectToAction(nameof(Index), filter);
    }

    [HttpPost("DeleteAllFiltered")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteAllFiltered([FromQuery] AppLogFilterDto filter)
    {
        var (success, error, count) = await _logService.DeleteAllFilteredAsync(filter);

        if (success)
            TempData["SuccessMessage"] = $"Filtreye uyan {count} log kaydı silindi.";
        else
            TempData["ErrorMessage"] = error;

        return RedirectToAction(nameof(Index), filter);
    }
}
