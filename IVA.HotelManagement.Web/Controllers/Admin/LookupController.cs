using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Heritage Tanım Listeleri (27.09.2026): rezervasyon kaynağı, ödeme yöntemi, gider kategorisi. Korumalı (sistem) kayıtların yalnız
/// adı ve sırası değişir; diğerleri (OTA'lar dahil) pasife alınabilir, hiç kullanılmıyorsa silinebilir. Yalnız Türkçe ad.
/// SaaS farkları: kaynak/ödeme otelin <c>LookupItems</c> tablosunda (Site Ayarları izinleri); gider kategorileri hedefin ayrı
/// tablosunda (kod yok, kayıtlar kimlikle bağlı) ve kendi izinleriyle (<c>expensecategories.*</c>) yönetilir. Eski
/// "Gider Kategorileri" ekranı bu sekmeye yönlenir.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
[RequirePermission("settings.view", "expensecategories.view")]
[Route("Admin/[controller]")]
public class LookupController : Controller
{
    public const string ExpenseTab = "expense-categories";

    private readonly ILookupService _lookups;
    private readonly IExpenseCategoryService _expenseCategories;
    private readonly IPermissionService _permissions;

    public LookupController(ILookupService lookups, IExpenseCategoryService expenseCategories, IPermissionService permissions)
    {
        _lookups = lookups;
        _expenseCategories = expenseCategories;
        _permissions = permissions;
    }

    public sealed record Tab(string Key, LookupKind? Kind, string Title, string Icon, string ViewPermission, string EditPermission);

    /// <summary>Adres parçası ↔ liste (URL okunur kalsın: ?tab=sources). 07.11.2026'dan beri İngilizce; eski Türkçe
    /// değerler (<see cref="LegacyTabs"/>) kalıcı yönlenir, eski formlardan gelen değer de kabul edilir.</summary>
    public static readonly IReadOnlyList<Tab> Tabs = new Tab[]
    {
        new("sources", LookupKind.ReservationSource, "Rezervasyon Kaynakları", "bi-signpost-split", "settings.view", "settings.edit"),
        // Görünen ad "Tahsilat Türleri" (06.11.2026): Finans → Ödeme Yöntemleri ekranıyla karışmasın; sekme anahtarı, izin ve veri aynı.
        new("payment-types", LookupKind.PaymentMethod, "Tahsilat Türleri", "bi-credit-card", "settings.view", "settings.edit"),
        new(ExpenseTab, null, "Gider Kategorileri", "bi-receipt", "expensecategories.view", "expensecategories.edit")
    };

    /// <summary>Ekrandaki satır (tanım ya da gider kategorisi).</summary>
    public sealed record Row(int Id, string? Code, string Name, bool IsSystem, bool IsOta, bool IsActive, int SortOrder, int Used);

    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin") || (User.IsInRole("Manager") && await _permissions.HasPermissionAsync("Manager", permission));

    private async Task<List<Tab>> VisibleTabsAsync()
    {
        var visible = new List<Tab>();
        foreach (var tab in Tabs)
            if (await CanAsync(tab.ViewPermission)) visible.Add(tab);
        return visible;
    }

    public static readonly IReadOnlyDictionary<string, string> LegacyTabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["kaynaklar"] = "sources",
        ["odeme"] = "payment-types",
        ["gider"] = ExpenseTab,
    };

    private static string? Normalize(string? tab) => tab != null && LegacyTabs.TryGetValue(tab, out var mapped) ? mapped : tab;

    private static Tab? Find(string? tab) => Tabs.FirstOrDefault(t => string.Equals(t.Key, Normalize(tab), StringComparison.OrdinalIgnoreCase));

    private static string ListUrl(string tab) => "/Admin/Lookup?tab=" + tab;

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(string? tab = null)
    {
        if (tab != null && LegacyTabs.TryGetValue(tab, out var renamed))
            return RedirectPermanent(ListUrl(renamed));
        ViewData["ActiveMenu"] = "Lookups";
        var visible = await VisibleTabsAsync();
        if (visible.Count == 0) return Forbid();
        var current = visible.FirstOrDefault(t => t == Find(tab)) ?? visible[0];

        List<Row> rows;
        if (current.Kind is { } kind)
        {
            var usage = await _lookups.UsageAsync(kind);
            rows = (await _lookups.GetAsync(kind))
                .Select(x => new Row(x.Id, x.Code, x.NameTr, x.IsSystem, LookupCodes.IsOta(x.Code), x.IsActive, x.SortOrder,
                    usage.GetValueOrDefault(x.Code)))
                .ToList();
        }
        else
        {
            rows = (await _expenseCategories.GetAllAsync(includeInactive: true))
                .Select(c => new Row(c.Id, null, c.Name, false, false, c.IsActive, c.SortOrder, c.ExpenseCount))
                .ToList();
        }

        ViewBag.Tabs = visible;
        ViewBag.Tab = current;
        ViewBag.CanEdit = await CanAsync(current.EditPermission);
        return View("~/Views/Admin/Lookups/Index.cshtml", rows);
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string? tab, string? name)
    {
        var current = Find(tab);
        if (current == null) return BadRequest();
        if (!await CanAsync(current.EditPermission)) return Forbid();

        if (current.Kind is { } kind)
        {
            var (success, error, item) = await _lookups.CreateAsync(kind, name ?? "");
            if (success) TempData["SuccessMessage"] = $"\"{item!.NameTr}\" eklendi.";
            else TempData["ErrorMessage"] = error;
        }
        else
        {
            // Gider formundaki hızlı ekleme ile aynı kurallar (ExpenseCategoryService.AddAsync): yeniler sona eklenir.
            var (category, error) = await _expenseCategories.AddAsync(name);
            if (error == null) TempData["SuccessMessage"] = CategoryMessage(category!.Name, "eklendi");
            else TempData["ErrorMessage"] = error;
        }
        return Redirect(ListUrl(current.Key));
    }

    [HttpPost("Update/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(int id, string? tab, string? name, bool isActive, int sortOrder, bool? wasActive = null)
    {
        var current = Find(tab);
        if (current == null) return BadRequest();
        if (!await CanAsync(current.EditPermission)) return Forbid();

        string? error;
        if (current.Kind != null)
            (_, error) = await _lookups.UpdateAsync(id, name ?? "", isActive, sortOrder);
        else
        {
            (var clean, error) = CleanName(name);
            if (error == null)
                (_, error) = await _expenseCategories.UpdateAsync(new ExpenseCategoryManageDto
                {
                    Id = id, Name = clean, IsActive = isActive, SortOrder = Math.Clamp(sortOrder, 0, 9999)
                });
        }
        // Mesaj işlemi açıkça söyler (pasife alındı/aktif edildi/kaydedildi); wasActive yalnız mesaj içindir.
        var done = (wasActive, isActive) switch
        {
            (true, false) => "pasife alındı",
            (false, true) => "aktif edildi",
            _ => "kaydedildi"
        };
        if (error == null)
            TempData["SuccessMessage"] = current.Kind == null && !string.IsNullOrWhiteSpace(name)
                ? CategoryMessage(name, done)
                : $"{(string.IsNullOrWhiteSpace(name) ? "Kayıt" : $"\"{name.Trim()}\"")} {done}.";
        else TempData["ErrorMessage"] = error;
        return Redirect(ListUrl(current.Key));
    }

    [HttpPost("Delete/{id:int}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, string? tab, string? itemName = null)
    {
        var current = Find(tab);
        if (current == null) return BadRequest();
        if (!await CanAsync(current.EditPermission)) return Forbid();

        var (success, error) = current.Kind != null
            ? await _lookups.DeleteAsync(id)
            : await _expenseCategories.DeleteAsync(id);
        if (success) TempData["SuccessMessage"] = string.IsNullOrWhiteSpace(itemName) ? "Kayıt silindi."
            : current.Kind == null ? CategoryMessage(itemName, "silindi") : $"\"{itemName.Trim()}\" silindi.";
        else TempData["ErrorMessage"] = error;
        return Redirect(ListUrl(current.Key));
    }

    /// <summary>Gider kategorisi sekmesinin sonuç mesajı: '"Yakıt" kategorisi pasife alındı.'</summary>
    public static string CategoryMessage(string name, string done) => $"\"{name.Trim()}\" kategorisi {done}.";

    private static (string Name, string? Error) CleanName(string? name)
    {
        var t = name?.Trim();
        if (string.IsNullOrEmpty(t)) return ("", "Ad zorunludur.");
        if (t.Length > LookupCodes.NameMaxLength) return ("", $"Ad en fazla {LookupCodes.NameMaxLength} karakter olabilir.");
        return (t, null);
    }
}
