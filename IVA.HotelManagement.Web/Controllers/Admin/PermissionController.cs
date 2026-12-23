using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin")]
[Route("Admin/[controller]")]
[IVA.HotelManagement.Web.Middleware.UnavailableInTenantHosting]
public class PermissionController : Controller
{
    private readonly IPermissionService _permissionService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<IdentityRole> _roleManager;

    public PermissionController(
        IPermissionService permissionService,
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager)
    {
        _permissionService = permissionService;
        _userManager = userManager;
        _roleManager = roleManager;
    }

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        var permissions = await _permissionService.GetAllPermissionsAsync();
        var rolePermissions = await _permissionService.GetRolePermissionsAsync("Manager");
        var managerUsers = await GetManagerUsersAsync();

        ViewBag.RolePermissions = rolePermissions
            .ToDictionary(x => x.PermissionKey, x => x.IsGranted);
        ViewBag.ManagerUsers = managerUsers;
        ViewBag.DefaultManagerPermissions = new HashSet<string>
        {
            "dashboard.view",
            "calendar.view",
            "reservations.view",
            "reservations.create",
            "reservations.edit",
            "expenses.view",
            "expenses.create",
            "expensecategories.view",
            "calendar.ical"
        };
        ViewBag.CriticalPermissions = new HashSet<string>
        {
            "reservations.delete",
            "expenses.delete",
            "settings.edit",
            "logs.view",
            "exchangerate.edit",
            "dashboard.finance",
            "pricing.edit",
            "payments.refund"
        };

        ViewData["ActiveMenu"] = "Permissions";

        return View("~/Views/Admin/Permission/Index.cshtml", permissions);
    }

    [HttpPost("Toggle")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Toggle(string permissionKey, bool isGranted)
    {
        await _permissionService.SetPermissionAsync("Manager", permissionKey, isGranted);
        return Json(new { success = true });
    }

    [HttpPost("ResetManagerDefaults")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ResetManagerDefaults()
    {
        await _permissionService.ResetRolePermissionsToDefaultsAsync("Manager");
        TempData["Success"] = "Manager rolü önerilen varsayılan yetkilere döndürüldü.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("SaveManagerUser")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveManagerUser(ManagerUserForm form)
    {
        if (!ModelState.IsValid)
        {
            TempData["Error"] = string.Join(" ", ModelState.Values
                .SelectMany(v => v.Errors)
                .Select(e => e.ErrorMessage));
            return RedirectToAction(nameof(Index));
        }

        await EnsureManagerRoleAsync();

        var email = form.Email.Trim();
        var fullName = form.FullName.Trim();
        ApplicationUser? user = null;

        if (!string.IsNullOrWhiteSpace(form.UserId))
        {
            user = await _userManager.FindByIdAsync(form.UserId);
            if (user == null)
            {
                TempData["Error"] = "Manager kullanıcısı bulunamadı.";
                return RedirectToAction(nameof(Index));
            }
        }

        var emailOwner = await _userManager.FindByEmailAsync(email);
        if (emailOwner != null && emailOwner.Id != user?.Id)
        {
            TempData["Error"] = "Bu e-posta adresi başka bir kullanıcı tarafından kullanılıyor.";
            return RedirectToAction(nameof(Index));
        }

        if (user == null)
        {
            if (string.IsNullOrWhiteSpace(form.NewPassword))
            {
                TempData["Error"] = "Yeni Manager kullanıcısı için şifre zorunludur.";
                return RedirectToAction(nameof(Index));
            }

            user = new ApplicationUser
            {
                FullName = fullName,
                UserName = email,
                Email = email,
                EmailConfirmed = true
            };

            var createResult = await _userManager.CreateAsync(user, form.NewPassword);
            if (!createResult.Succeeded)
            {
                TempData["Error"] = FormatIdentityErrors(createResult);
                return RedirectToAction(nameof(Index));
            }
        }
        else
        {
            user.FullName = fullName;
            user.Email = email;
            user.UserName = email;
            user.NormalizedEmail = _userManager.NormalizeEmail(email);
            user.NormalizedUserName = _userManager.NormalizeName(email);

            var updateResult = await _userManager.UpdateAsync(user);
            if (!updateResult.Succeeded)
            {
                TempData["Error"] = FormatIdentityErrors(updateResult);
                return RedirectToAction(nameof(Index));
            }

            if (!string.IsNullOrWhiteSpace(form.NewPassword))
            {
                var token = await _userManager.GeneratePasswordResetTokenAsync(user);
                var passwordResult = await _userManager.ResetPasswordAsync(user, token, form.NewPassword);
                if (!passwordResult.Succeeded)
                {
                    TempData["Error"] = FormatIdentityErrors(passwordResult);
                    return RedirectToAction(nameof(Index));
                }
            }
        }

        if (!await _userManager.IsInRoleAsync(user, "Manager"))
        {
            var roleResult = await _userManager.AddToRoleAsync(user, "Manager");
            if (!roleResult.Succeeded)
            {
                TempData["Error"] = FormatIdentityErrors(roleResult);
                return RedirectToAction(nameof(Index));
            }
        }

        TempData["Success"] = string.IsNullOrWhiteSpace(form.UserId)
            ? "Manager kullanıcısı oluşturuldu."
            : "Manager kullanıcı bilgileri güncellendi.";

        return RedirectToAction(nameof(Index));
    }

    private async Task EnsureManagerRoleAsync()
    {
        if (!await _roleManager.RoleExistsAsync("Manager"))
            await _roleManager.CreateAsync(new IdentityRole("Manager"));
    }

    private async Task<List<ManagerUserViewModel>> GetManagerUsersAsync()
    {
        await EnsureManagerRoleAsync();
        var users = await _userManager.GetUsersInRoleAsync("Manager");

        return users
            .OrderBy(u => u.FullName)
            .Select(u => new ManagerUserViewModel
            {
                Id = u.Id,
                FullName = u.FullName,
                Email = u.Email ?? string.Empty,
                UserName = u.UserName ?? string.Empty,
                EmailConfirmed = u.EmailConfirmed,
                LockoutEnd = u.LockoutEnd
            })
            .ToList();
    }

    private static string FormatIdentityErrors(IdentityResult result)
        => string.Join(" ", result.Errors.Select(e => e.Description));
}

public sealed class ManagerUserForm
{
    public string? UserId { get; set; }

    [Required(ErrorMessage = "Ad soyad zorunludur.")]
    [MaxLength(100, ErrorMessage = "Ad soyad en fazla 100 karakter olabilir.")]
    public string FullName { get; set; } = string.Empty;

    [Required(ErrorMessage = "E-posta zorunludur.")]
    [EmailAddress(ErrorMessage = "Geçerli bir e-posta girin.")]
    public string Email { get; set; } = string.Empty;

    [DataType(DataType.Password)]
    public string? NewPassword { get; set; }
}

public sealed class ManagerUserViewModel
{
    public string Id { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public bool EmailConfirmed { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
}
