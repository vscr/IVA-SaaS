using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Gider kategorileri artık Heritage gibi Tanım Listeleri ekranının "Gider Kategorileri" sekmesinde yönetilir; eski adresler
/// (yer imleri) oraya yönlenir.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class ExpenseCategoryController : Controller
{
    [HttpGet("")]
    [HttpGet("Create")]
    [HttpGet("Edit/{id}")]
    public IActionResult Index() => Redirect("/Admin/Lookup?tab=" + LookupController.ExpenseTab);
}
