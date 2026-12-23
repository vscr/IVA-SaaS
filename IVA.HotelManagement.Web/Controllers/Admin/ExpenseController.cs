using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager")]
[Route("Admin/[controller]")]
public class ExpenseController : Controller
{
    private readonly IExpenseService _expenseService;
    private readonly IExpenseCategoryService _expenseCategoryService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IPermissionService _permissions;

    /// <summary>Kategori ekleme izni, Tanım Listeleri → Gider Kategorileri ile aynı.</summary>
    public const string CategoryEditPermission = "expensecategories.edit";

    public ExpenseController(
        IExpenseService expenseService,
        IExpenseCategoryService expenseCategoryService,
        UserManager<ApplicationUser> userManager,
        IPermissionService permissions)
    {
        _expenseService = expenseService;
        _expenseCategoryService = expenseCategoryService;
        _userManager = userManager;
        _permissions = permissions;
    }

    [HttpGet("")]
    [RequirePermission("expenses.view")]
    public async Task<IActionResult> Index(ExpenseFilterDto filter)
    {
        var result = await _expenseService.GetFilteredAsync(filter);
        await PopulateCategoryDropdownAsync();
        ViewBag.Filter = filter;

        var allFilter = new ExpenseFilterDto
        {
            SearchTerm = filter.SearchTerm,
            ExpenseCategoryId = filter.ExpenseCategoryId,
            DateFrom = filter.DateFrom,
            DateTo = filter.DateTo,
            Page = 1,
            PageSize = int.MaxValue
        };
        var allResult = await _expenseService.GetFilteredAsync(allFilter);
        ViewBag.TotalAmount = allResult.Items.Sum(e => e.Amount);

        return View("~/Views/Admin/Expenses/Index.cshtml", result);
    }

    [HttpGet("Create")]
    [RequirePermission("expenses.create")]
    public async Task<IActionResult> Create()
    {
        await PopulateCategoryDropdownAsync();
        return View("~/Views/Admin/Expenses/Create.cshtml", new ExpenseCreateDto());
    }

    [HttpPost("Create")]
    [RequirePermission("expenses.create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ExpenseCreateDto dto)
    {
        if (!ModelState.IsValid)
        {
            await PopulateCategoryDropdownAsync();
            return View("~/Views/Admin/Expenses/Create.cshtml", dto);
        }

        var user = await _userManager.GetUserAsync(User);
        var (success, error) = await _expenseService.CreateAsync(dto, user?.FullName);

        if (!success)
        {
            AddServiceError(error!);
            await PopulateCategoryDropdownAsync();
            return View("~/Views/Admin/Expenses/Create.cshtml", dto);
        }

        TempData["SuccessMessage"] = "Gider kaydı eklendi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpGet("Edit/{id}")]
    [RequirePermission("expenses.edit")]
    public async Task<IActionResult> Edit(int id)
    {
        var dto = await _expenseService.GetForEditAsync(id);
        if (dto == null) return NotFound();

        await PopulateCategoryDropdownAsync(dto.ExpenseCategoryId);
        return View("~/Views/Admin/Expenses/Edit.cshtml", dto);
    }

    [HttpPost("Edit/{id}")]
    [RequirePermission("expenses.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, ExpenseCreateDto dto)
    {
        dto.Id = id;
        // Kayıtlı (değiştirilmemiş) kategori pasif olsa da listede kalır.
        var storedCategoryId = (await _expenseService.GetForEditAsync(id))?.ExpenseCategoryId;

        if (!ModelState.IsValid)
        {
            await PopulateCategoryDropdownAsync(storedCategoryId);
            return View("~/Views/Admin/Expenses/Edit.cshtml", dto);
        }

        var (success, error) = await _expenseService.UpdateAsync(dto);

        if (!success)
        {
            AddServiceError(error!);
            await PopulateCategoryDropdownAsync(storedCategoryId);
            return View("~/Views/Admin/Expenses/Edit.cshtml", dto);
        }

        TempData["SuccessMessage"] = "Gider kaydı güncellendi.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("Delete/{id}")]
    [RequirePermission("expenses.delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var (success, error) = await _expenseService.DeleteAsync(id);

        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success
            ? "Gider kaydı silindi."
            : error;

        return RedirectToAction(nameof(Index));
    }

    /// <summary>Gider formundan sayfa yenilenmeden kategori ekleme (girilen tutar/açıklama kaybolmaz). İzin ve
    /// antiforgery Tanım Listeleri'ndeki ekleme ile aynı; kayıt oturumdaki otelin tablosuna gider. Yanıt JSON:
    /// başarıda yeni kategori (form onu seçer), hatada alanın altında gösterilecek mesaj.</summary>
    [HttpPost("AddCategory")]
    [RequirePermission(CategoryEditPermission)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddCategory(string? name)
    {
        var (category, error) = await _expenseCategoryService.AddAsync(name);
        if (error != null)
            return BadRequest(new { ok = false, error });
        return Json(new
        {
            ok = true,
            id = category!.Id,
            name = category.Name,
            message = LookupController.CategoryMessage(category.Name, "eklendi")
        });
    }

    // Servisin kategori hatası özetle birlikte alanın altında da görünür.
    private void AddServiceError(string error) =>
        ModelState.AddModelError(error.Contains("kategori", StringComparison.OrdinalIgnoreCase)
            ? nameof(ExpenseCreateDto.ExpenseCategoryId) : string.Empty, error);

    private async Task<bool> CanAddCategoryAsync() =>
        User.IsInRole("Admin") || (User.IsInRole("Manager") && await _permissions.HasPermissionAsync("Manager", CategoryEditPermission));

    /// <summary>Aktif kategoriler; düzenlemede giderin kayıtlı kategorisi pasifse "(pasif)" etiketiyle listenin başına eklenir
    /// (değiştirmeden kaydedilince kategori aynı kalır). Yeni Gider'de pasif kategori listede yoktur.</summary>
    private async Task PopulateCategoryDropdownAsync(int? storedCategoryId = null)
    {
        ViewBag.CanAddCategory = await CanAddCategoryAsync();
        var categories = (await _expenseCategoryService.GetActiveAsync())
            .Select(c => new SelectListItem
            {
                Value = c.Id.ToString(),
                Text = c.Name
            })
            .ToList();
        if (storedCategoryId is int storedId && categories.All(c => c.Value != storedId.ToString())
            && await _expenseCategoryService.GetByIdAsync(storedId) is { IsActive: false } stored)
            categories.Insert(0, new SelectListItem { Value = stored.Id.ToString(), Text = PassiveLabel(stored.Name) });
        ViewBag.Categories = categories;
    }

    public static string PassiveLabel(string name) => $"{name} (pasif)";
}
