using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Panelin kök adresi (/Admin, /admin): giriş yapmış kullanıcı panele, anonim kullanıcı giriş sayfasına gider (W-01).
/// Yetki kontrolü panelin kendisinde kalır; burası yalnız yönlendirir. Platform alanında bu denetleyici izinli listede
/// olmadığı için TenantMiddleware 404 döner.
/// </summary>
[Authorize]
[Route("Admin")]
public class AdminRootController : Controller
{
    [HttpGet("")]
    public IActionResult Index() => Redirect("/Admin/Dashboard");
}
