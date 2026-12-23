using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager,Staff")]
[StaffLeastPrivilege]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PwaLinkController : Controller
{
    // Outside the manifest scope. The destination still runs its own role/module/record checks.
    [HttpGet("/panel-open")]
    [StaffAllowed]
    public IActionResult Open(string? u)
    {
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        return View("~/Views/Admin/PwaLink/Open.cshtml", ModelState.IsValid ? AdminPwaLink.Normalize(u) : "/Admin");
    }
}
