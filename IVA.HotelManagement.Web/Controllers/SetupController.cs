using System.Globalization;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models.Setup;
using IVA.HotelManagement.Web.Services;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Controllers;

/// <summary>
/// İlk kurulum sihirbazı (docs/SETUP_WIZARD_REDESIGN.md). Dokuz adım; her adım kendi verisini kaydeder, sahip
/// istediği an çıkıp kaldığı adımdan devam eder (<see cref="SetupWizardState"/>). Sihirbaz bitince panel açılır; misafir
/// sitesi yalnız yayın kontrol listesi tamamsa ve sahip "Siteyi yayınla" derse açılır (<see cref="SitePublication"/>).
/// Kurulumu bitmiş otelde sihirbaz hiç çalışmaz: her istek panele yönlenir.
/// Çok kiracılı modda hesap platformda açılır, sihirbaz yalnız giriş yapmış Sahip/Yönetici içindir. Tek kiracılı modda
/// ilk yönetici hesabı "Account" adımında açılır.
/// </summary>
[AllowAnonymous]
[Route("Setup")]
public class SetupController : Controller
{
    private const string BrandFolder = "brand";
    private const string SiteFolder = "site";

    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly RoleManager<IdentityRole> _roleManager;
    private readonly IFileUploadService _files;
    private readonly ISiteSettingService _settings;
    private readonly IRoomImageService _roomImages;
    private readonly PublishReadinessService _readiness;
    private readonly IOnlinePaymentAvailability _onlinePayment;
    private readonly ITenantContext? _tenant;
    private readonly bool _tenantHosting;

    public SetupController(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        RoleManager<IdentityRole> roleManager,
        IFileUploadService files,
        ISiteSettingService settings,
        IRoomImageService roomImages,
        PublishReadinessService readiness,
        IOnlinePaymentAvailability onlinePayment,
        IOptions<TenantHostingOptions> tenantOptions,
        ITenantContext? tenant = null)
    {
        _context = context;
        _userManager = userManager;
        _signInManager = signInManager;
        _roleManager = roleManager;
        _files = files;
        _settings = settings;
        _roomImages = roomImages;
        _readiness = readiness;
        _onlinePayment = onlinePayment;
        _tenant = tenant;
        _tenantHosting = tenantOptions.Value.EnableMultiTenantHosting;
    }

    // ------------------------------------------------------------------ giriş, yetki, durum

    [HttpGet("")]
    public async Task<IActionResult> Index()
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        return await RenderStepAsync(state.CurrentStep, state);
    }

    [HttpGet("Step/{step:int}")]
    public async Task<IActionResult> Step(int step)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (!state.CanOpen(step)) return Redirect("/Setup");
        return await RenderStepAsync(step, state);
    }

    private async Task<IActionResult?> GuardAsync()
    {
        if (await IsSetupCompletedAsync()) return Redirect("/Admin/Dashboard");

        if (User.Identity?.IsAuthenticated != true)
        {
            // Tek kiracılı ilk açılış: henüz yönetici yoksa hesap adımı.
            if (!_tenantHosting && !await AdminExistsAsync()) return Redirect("/Setup/Account");
            return Challenge();
        }

        // Kurulumu yalnız otelin Sahip/Yöneticisi (Admin rolü) yapar; personel ve acente yapamaz.
        return User.IsInRole("Admin") ? null : Forbid();
    }

    private async Task<bool> IsSetupCompletedAsync() =>
        SitePublication.IsTrue(await _settings.GetValueAsync(SitePublication.SetupCompletedKey));

    private async Task<bool> AdminExistsAsync() =>
        await _roleManager.RoleExistsAsync("Admin") && (await _userManager.GetUsersInRoleAsync("Admin")).Count > 0;

    private async Task<SetupWizardState> LoadStateAsync() =>
        SetupWizardState.Parse(await _settings.GetValueAsync(SetupWizardState.SettingKey));

    private Task SaveStateAsync(SetupWizardState state) =>
        _settings.SetValueAsync(SetupWizardState.SettingKey, state.Serialize());

    /// <summary>Adım kaydedildikten sonra: işaretle ve "nav" düğmesine göre yönlendir.</summary>
    private async Task<IActionResult> AfterSaveAsync(SetupWizardState state, int step, string? nav)
    {
        state.MarkDone(step);
        await SaveStateAsync(state);
        return nav switch
        {
            "exit" => Redirect("/Hazirlaniyor"),
            "stay" => Redirect($"/Setup/Step/{step}"),
            _ => Redirect($"/Setup/Step/{Math.Min(step + 1, SetupWizardState.LastStep)}")
        };
    }

    private async Task<IActionResult?> SkipAsync(SetupWizardState state, int step, string? nav)
    {
        if (nav != "skip" || !SetupWizardState.SkippableSteps.Contains(step)) return null;
        ModelState.Clear();
        return await AfterSaveAsync(state, step, "next");
    }

    private async Task<IActionResult> RenderStepAsync(int step, SetupWizardState state, object? model = null)
    {
        var values = await _settings.GetAllAsync();
        var tenantName = _tenant?.IsResolved == true ? _tenant.Tenant.Name : null;
        ViewBag.Chrome = new SetupChrome
        {
            Step = step,
            Done = state.Done,
            CurrentStep = state.CurrentStep,
            HotelName = SiteBranding.NameOrProduct(values, tenantName),
            PackageName = await PackageNameAsync(),
            Skippable = SetupWizardState.SkippableSteps.Contains(step)
        };
        ViewBag.TenantHosting = _tenantHosting;

        model ??= step switch
        {
            1 => await LoadBusinessAsync(values),
            2 => await LoadRoomTypesAsync(state, values),
            3 => await LoadPricesAsync(state),
            4 => LoadRules(values),
            5 => await LoadPaymentAsync(values),
            6 => await LoadContentAsync(state, values),
            7 => await LoadImagesAsync(state, values),
            8 => LoadLegal(values),
            _ => null
        };

        if (step == SetupWizardState.LastStep)
        {
            ViewBag.Readiness = await _readiness.EvaluateAsync();
            ViewBag.AllStepsDone = state.AllStepsBeforeSummaryDone;
        }

        return View($"~/Views/Setup/Step{step}.cshtml", model);
    }

    private async Task<string> PackageNameAsync()
    {
        var tenantId = _context.CurrentTenantId;
        if (tenantId == Guid.Empty) return string.Empty;
        var tenant = await _context.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => new { t.PackageName, t.AllowedModulesJson }).FirstOrDefaultAsync();
        return tenant == null ? string.Empty : TenantPackages.Resolve(tenant.PackageName, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
    }

    // ------------------------------------------------------------------ 0 — yönetici hesabı (tek kiracılı mod)

    [HttpGet("Account")]
    public async Task<IActionResult> Account()
    {
        if (_tenantHosting) return Redirect("/Setup");
        if (await IsSetupCompletedAsync()) return Redirect("/Admin/Dashboard");
        if (User.Identity?.IsAuthenticated == true) return Redirect("/Setup");
        if (await AdminExistsAsync()) return Challenge();
        ViewBag.Chrome = new SetupChrome { Step = 0, HotelName = SiteBranding.ProductName };
        return View("~/Views/Setup/Account.cshtml", new SetupAccountModel());
    }

    [HttpPost("Account")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("setupByIp")]
    public async Task<IActionResult> Account(SetupAccountModel model)
    {
        if (_tenantHosting) return Redirect("/Setup");
        if (await IsSetupCompletedAsync()) return Redirect("/Admin/Dashboard");
        if (User.Identity?.IsAuthenticated == true) return Redirect("/Setup");
        if (await AdminExistsAsync()) return Challenge();

        if (ModelState.IsValid && await _userManager.FindByEmailAsync(model.AdminEmail.Trim()) != null)
            ModelState.AddModelError(nameof(model.AdminEmail), "Bu e-posta adresi zaten bir kullanıcı tarafından kullanılıyor.");

        ViewBag.Chrome = new SetupChrome { Step = 0, HotelName = SiteBranding.ProductName };
        if (!ModelState.IsValid) return View("~/Views/Setup/Account.cshtml", model);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var admin = await CreateAdminUserAsync(model);
        if (admin == null)
        {
            await transaction.RollbackAsync();
            return View("~/Views/Setup/Account.cshtml", model);
        }
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();

        await _signInManager.SignInAsync(admin, isPersistent: false);
        return Redirect("/Setup");
    }

    private async Task<ApplicationUser?> CreateAdminUserAsync(SetupAccountModel model)
    {
        foreach (var roleName in new[] { "Admin", "Manager", "Guest" })
            if (!await _roleManager.RoleExistsAsync(roleName))
                await _roleManager.CreateAsync(new IdentityRole(roleName));

        var admin = new ApplicationUser
        {
            FullName = model.AdminFullName.Trim(),
            UserName = model.AdminEmail.Trim(),
            Email = model.AdminEmail.Trim(),
            EmailConfirmed = true
        };

        var created = await _userManager.CreateAsync(admin, model.AdminPassword);
        if (!created.Succeeded)
        {
            foreach (var error in created.Errors) ModelState.AddModelError(string.Empty, error.Description);
            return null;
        }

        var role = await _userManager.AddToRoleAsync(admin, "Admin");
        if (!role.Succeeded)
        {
            foreach (var error in role.Errors) ModelState.AddModelError(string.Empty, error.Description);
            return null;
        }

        // Kurulum yöneticisi bu otelin Sahibidir (tek kiracılı modda zararsız).
        var tenantId = _context.CurrentTenantId;
        if (tenantId != Guid.Empty)
            _context.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = admin.Id, Role = TenantRole.Owner, IsActive = true });

        return admin;
    }

    // ------------------------------------------------------------------ 1 — işletme bilgileri

    private async Task<SetupBusinessModel> LoadBusinessAsync(IReadOnlyDictionary<string, string?> values)
    {
        string? V(string key) => values.GetValueOrDefault(key);
        var tenantName = _tenant?.IsResolved == true ? _tenant.Tenant.Name : null;
        // site_name boşsa ya da eski tohum değeriyse otelin platformdaki adı önerilir.
        var businessName = SiteBranding.Name(values, tenantName);

        var contactEmail = V("contact_email");
        if (string.IsNullOrWhiteSpace(contactEmail))
            contactEmail = (await _userManager.GetUserAsync(User))?.Email;

        return new SetupBusinessModel
        {
            BusinessName = businessName,
            BusinessType = BusinessTypes.Find(V(BusinessTypes.SettingKey))?.Value ?? BusinessTypes.Default,
            ContactPhone = V("contact_phone"),
            ContactEmail = contactEmail,
            WhatsappNumber = V("whatsapp_number"),
            InstagramUrl = V("instagram_url"),
            ContactAddress = V("contact_address"),
            MapUrl = V("contact_map_url"),
            TimeZoneId = _tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : "Europe/Istanbul"
        };
    }

    [HttpPost("Step/1")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveBusiness(SetupBusinessModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();

        var type = BusinessTypes.Find(model.BusinessType);
        if (type == null) ModelState.AddModelError(nameof(model.BusinessType), "Geçersiz işletme türü.");
        if (string.IsNullOrWhiteSpace(model.ContactPhone) && string.IsNullOrWhiteSpace(model.ContactEmail))
            ModelState.AddModelError(nameof(model.ContactPhone), "Telefon ya da e-postadan en az biri gerekli.");
        if (!MapEmbed.TryNormalize(model.MapUrl, out var mapEmbedUrl, out var mapError))
            ModelState.AddModelError(nameof(model.MapUrl), mapError ?? "Harita bağlantısı geçersiz.");

        if (!ModelState.IsValid) return await RenderStepAsync(1, state, model);

        var name = model.BusinessName.Trim();
        await Set("site_name", name);
        await Set("business_name", name);
        await Set(BusinessTypes.SettingKey, type!.Value);
        await Set(BusinessTypes.SchemaSettingKey, type.SchemaType);
        await Set("contact_phone", model.ContactPhone?.Trim());
        await Set("contact_email", model.ContactEmail?.Trim());
        await Set("contact_address", model.ContactAddress?.Trim());
        await Set("contact_map_url", mapEmbedUrl);
        await Set("instagram_url", model.InstagramUrl?.Trim());
        await Set("whatsapp_number", new string((model.WhatsappNumber ?? "").Where(char.IsDigit).ToArray()));

        return await AfterSaveAsync(state, 1, nav);
    }

    // ------------------------------------------------------------------ 2 — oda tipleri ve odalar

    private async Task<List<RoomType>> WizardTypesAsync(SetupWizardState state) =>
        await _context.RoomTypes
            .Include(t => t.Rooms).ThenInclude(r => r.Translations)
            .Include(t => t.Translations)
            .Where(t => state.RoomTypeIds.Contains(t.Id))
            .OrderBy(t => t.SortOrder).ThenBy(t => t.Id)
            .ToListAsync();

    private static SetupRoomTypeInput DefaultTypeInput(string? businessType)
    {
        var naming = SetupDefaults.ForBusinessType(businessType);
        return new SetupRoomTypeInput { Name = naming.TypeName, Count = 1, CodePrefix = naming.CodePrefix, FirstNumber = naming.FirstNumber };
    }

    private async Task<SetupRoomTypesModel> LoadRoomTypesAsync(SetupWizardState state, IReadOnlyDictionary<string, string?> values)
    {
        var businessType = values.GetValueOrDefault(BusinessTypes.SettingKey);
        var types = await WizardTypesAsync(state);
        // Giriş biçimi: son kaydedilen; hiç kaydedilmediyse bungalov/villa/apart/butik otelde "her birim ayrı".
        // Biçim bilgisi olmadan açılmış tipler (eski sihirbaz) oda tipi girişiyle açılır.
        var mode = state.RoomsMode
            ?? (types.Count == 0 && SetupDefaults.PrefersUnits(businessType) ? SetupWizardState.UnitsMode : SetupWizardState.TypesMode);
        var units = types.Select(t => new SetupUnitInput
        {
            Id = t.Id,
            Name = t.Name,
            Adults = t.Capacity,
            Children = t.MaxChildren,
            Price = t.BasePrice > 0 ? t.BasePrice : null,
            RoomCount = t.Rooms.Count
        }).ToList();

        if (types.Count == 0)
            return PrepareRooms(new SetupRoomTypesModel { Mode = mode, Types = [DefaultTypeInput(businessType)] }, businessType);

        var naming = SetupDefaults.ForBusinessType(businessType);
        return new SetupRoomTypesModel
        {
            Mode = mode,
            Units = units,
            Types = types.Select(t =>
            {
                var rooms = t.Rooms.OrderBy(r => r.Id).ToList();
                return new SetupRoomTypeInput
                {
                    Id = t.Id,
                    Name = t.Name,
                    Count = rooms.Count,
                    CodePrefix = naming.CodePrefix,
                    FirstNumber = naming.FirstNumber,
                    BaseGuestCount = t.BaseGuestCount,
                    Capacity = t.Capacity,
                    MaxChildren = t.MaxChildren,
                    BedLayout = t.BedLayout,
                    AreaSqm = t.AreaSqm,
                    ViewDescription = t.ViewDescription,
                    PriceIncludesBreakfast = t.PriceIncludesBreakfast,
                    Description = rooms.FirstOrDefault()?.Description,
                    Rooms = rooms.Select(r => new SetupRoomInput { Id = r.Id, Code = r.RoomCode, Name = r.Name }).ToList()
                };
            }).ToList()
        };
    }

    /// <summary>Sayfanın iki bölümü de en az bir satırla açılsın (gizli bölüm boş kalmasın).</summary>
    private static SetupRoomTypesModel PrepareRooms(SetupRoomTypesModel model, string? businessType)
    {
        model.Mode = model.IsUnits ? SetupWizardState.UnitsMode : SetupWizardState.TypesMode;
        if (model.Types.Count == 0) model.Types.Add(DefaultTypeInput(businessType));
        if (model.Units.Count == 0)
            model.Units.Add(new SetupUnitInput { Name = SetupDefaults.NextUnitName(businessType, []) });
        return model;
    }

    private Task<IActionResult> RenderRoomsAsync(SetupWizardState state, SetupRoomTypesModel model, string? businessType) =>
        RenderStepAsync(2, state, PrepareRooms(model, businessType));

    /// <summary>Kaydedilmeyen bölümün bağlama hataları kaydı engellemesin (ör. gizli bölümde boşaltılmış sayı alanı).</summary>
    private void DropModelState(string prefix)
    {
        foreach (var key in ModelState.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            ModelState.Remove(key);
    }

    /// <summary>
    /// Boş ad için çerçevenin İngilizce "The Name field is required." iletisini kaldırır; yerine Türkçe ve satırı
    /// adlandıran ileti (ör. "2. birim: birim adı zorunludur.") yazılır.
    /// </summary>
    private void DropImplicitNameRequired(string prefix)
    {
        foreach (var key in ModelState.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal)
                     && e.Key.EndsWith("].Name", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(e.Value?.AttemptedValue))
                     .Select(e => e.Key).ToList())
            ModelState.Remove(key);
    }

    [HttpPost("Step/2")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveRoomTypes(SetupRoomTypesModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        model.Types ??= new();
        model.Units ??= new();
        var businessType = await _settings.GetValueAsync(BusinessTypes.SettingKey);
        // Biçim gelmezse (eski form, testler) oda tipi girişi.
        model.Mode = model.Mode == SetupWizardState.UnitsMode ? SetupWizardState.UnitsMode : SetupWizardState.TypesMode;

        if (nav == "addtype")
        {
            ModelState.Clear();
            model.Mode = SetupWizardState.TypesMode;
            if (model.Types.Count(t => !t.Remove) < SetupDefaults.MaxRoomTypes)
            {
                // Yeni satır boş adla gelir: ilk tipin varsayılan adıyla çakışmasın.
                var added = DefaultTypeInput(businessType);
                added.Name = string.Empty;
                model.Types.Add(added);
            }
            return await RenderRoomsAsync(state, model, businessType);
        }

        if (nav is "addunit" or "fillunits")
        {
            ModelState.Clear();
            model.Mode = SetupWizardState.UnitsMode;
            var target = nav == "addunit" ? model.Units.Count(u => !u.Remove) + 1 : model.UnitTarget;
            AddUnits(model, businessType, target);
            return await RenderRoomsAsync(state, model, businessType);
        }

        if (model.IsUnits) return await SaveUnitsAsync(model, state, businessType, nav);

        DropModelState(nameof(model.Units));
        DropModelState(nameof(model.UnitTarget));
        DropImplicitNameRequired(nameof(model.Types));
        var existing = await WizardTypesAsync(state);
        var kept = model.Types.Where(t => !t.Remove).ToList();
        ValidateRoomTypes(model, kept, existing);
        await ValidateNamesAndCodesAsync(model, kept, existing);
        if (!ModelState.IsValid) return await RenderRoomsAsync(state, model, businessType);

        await using var transaction = await _context.Database.BeginTransactionAsync();

        // Kaldırılan tipler: sihirbazın açtığı odalarla birlikte silinir (rezervasyonu olan oda silinmez).
        if (!await RemoveDroppedTypesAsync(existing, kept.Select(k => k.Id)))
        {
            await transaction.RollbackAsync();
            return await RenderRoomsAsync(state, model, businessType);
        }

        var usedCodes = await _context.Rooms.Select(r => r.RoomCode).ToListAsync();
        var ids = new List<int>();
        var sort = 0;
        foreach (var input in kept)
        {
            var type = existing.FirstOrDefault(e => e.Id == input.Id);
            if (type == null)
            {
                type = new RoomType { TenantId = _context.CurrentTenantId };
                _context.RoomTypes.Add(type);
            }
            type.Name = input.Name.Trim();
            type.SortOrder = sort++;
            type.BaseGuestCount = input.BaseGuestCount;
            type.Capacity = input.Capacity;
            type.MaxChildren = input.MaxChildren;
            type.BedLayout = Text(input.BedLayout);
            type.AreaSqm = input.AreaSqm > 0 ? input.AreaSqm : null;
            type.ViewDescription = Text(input.ViewDescription);
            type.PriceIncludesBreakfast = input.PriceIncludesBreakfast;
            type.UpdatedAt = DateTime.UtcNow;

            // Mevcut odalar: kod/ad düzeltmeleri.
            var rooms = type.Rooms.OrderBy(r => r.Id).ToList();
            foreach (var room in rooms)
            {
                var edit = input.Rooms.FirstOrDefault(r => r.Id == room.Id);
                if (edit == null) continue;
                room.RoomCode = edit.Code.Trim();
                room.Name = edit.Name.Trim();
            }

            // Adet azaldıysa sondan eksilt; arttıysa yeni kodlarla oda aç.
            if (rooms.Count > input.Count)
            {
                var extra = rooms.Skip(input.Count).ToList();
                if (!await RemoveRoomsAsync(extra))
                {
                    await transaction.RollbackAsync();
                    ModelState.AddModelError(string.Empty, $"'{type.Name}' tipinin rezervasyonu olan odası var; oda sayısı azaltılamaz.");
                    return await RenderRoomsAsync(state, model, businessType);
                }
                rooms = rooms.Take(input.Count).ToList();
            }
            else if (rooms.Count < input.Count)
            {
                usedCodes.AddRange(rooms.Select(r => r.RoomCode));
                var codes = SetupDefaults.GenerateCodes(input.CodePrefix, input.FirstNumber, input.Count - rooms.Count, usedCodes);
                usedCodes.AddRange(codes);
                var ordinal = rooms.Count;
                foreach (var code in codes)
                {
                    var room = new Room
                    {
                        RoomCode = code,
                        Name = SetupDefaults.RoomName(type.Name, ++ordinal),
                        BasePrice = type.BasePrice,
                        ExtraGuestPrice = type.ExtraGuestPrice,
                        IsActive = true,
                        RoomType = type
                    };
                    _context.Rooms.Add(room);
                    rooms.Add(room);
                }
            }

            foreach (var room in rooms)
            {
                ApplyTypeToRoom(type, room);
                if (input.Description != null) room.Description = Text(input.Description);
            }

            await _context.SaveChangesAsync();
            ids.Add(type.Id);
        }

        await transaction.CommitAsync();
        state.RoomTypeIds = ids;
        state.RoomsMode = SetupWizardState.TypesMode;
        // Sonraki adımlar oda tiplerine bağlı; tipler değişince fiyat adımı yeniden onaylanmalı.
        if (existing.Count != kept.Count || kept.Any(k => k.Id == 0)) state.Done.Remove(3);
        return await AfterSaveAsync(state, 2, nav);
    }

    /// <summary>Sihirbazın açıp formdan çıkarılan tipleri odalarıyla siler; rezervasyonu olan oda varsa hata yazar.</summary>
    private async Task<bool> RemoveDroppedTypesAsync(List<RoomType> existing, IEnumerable<int> keptIds)
    {
        var keep = keptIds.ToHashSet();
        foreach (var removed in existing.Where(e => !keep.Contains(e.Id)).ToList())
        {
            if (!await RemoveRoomsAsync(removed.Rooms.ToList()))
            {
                ModelState.AddModelError(string.Empty, $"'{removed.Name}' tipinin rezervasyonu olan odası var; tip kaldırılamaz.");
                return false;
            }
            _context.RoomTypes.Remove(removed);
        }
        await _context.SaveChangesAsync();
        return true;
    }

    // ---------------------------------------------- 2 — "her birim ayrı": birim başına bir oda tipi ve bir oda

    /// <summary>"Birim ekle" ve "N birim oluştur": listeyi hedef sayıya tamamlar; var olan birimleri hiç silmez.</summary>
    private static void AddUnits(SetupRoomTypesModel model, string? businessType, int? target)
    {
        var active = model.Units.Where(u => !u.Remove).ToList();
        if (target is null or < 1)
        {
            model.Notice = "Kaç birim olacağını yazın.";
            return;
        }
        if (target > SetupDefaults.MaxUnits)
        {
            target = SetupDefaults.MaxUnits;
            model.Notice = $"Sihirbazda en fazla {SetupDefaults.MaxUnits} birim açılabilir.";
        }
        if (active.Count >= target)
        {
            model.Notice ??= active.Count == SetupDefaults.MaxUnits
                ? $"Sihirbazda en fazla {SetupDefaults.MaxUnits} birim açılabilir."
                : $"Listede zaten {active.Count} birim var. Fazla birimi \"Kaldır\" ile çıkarabilirsiniz.";
            return;
        }

        // Yeni birim son birimin kişi sayısını ve fiyatını alır; sahip yalnız farklı olanı düzeltir.
        var template = active.LastOrDefault();
        model.FocusUnit = model.Units.Count;
        while (active.Count < target)
        {
            var unit = new SetupUnitInput
            {
                Name = SetupDefaults.NextUnitName(businessType, model.Units.Select(u => u.Name)),
                Adults = template?.Adults ?? 2,
                Children = template?.Children ?? 0,
                Price = template?.Price
            };
            model.Units.Add(unit);
            active.Add(unit);
        }
    }

    private async Task<IActionResult> SaveUnitsAsync(SetupRoomTypesModel model, SetupWizardState state, string? businessType, string? nav)
    {
        DropModelState(nameof(model.Types));
        DropModelState(nameof(model.UnitTarget));
        DropImplicitNameRequired(nameof(model.Units));
        var existing = await WizardTypesAsync(state);
        var kept = model.Units.Where(u => !u.Remove).ToList();
        await ValidateUnitsAsync(model, kept, existing);
        if (!ModelState.IsValid) return await RenderRoomsAsync(state, model, businessType);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        if (!await RemoveDroppedTypesAsync(existing, kept.Select(k => k.Id)))
        {
            await transaction.RollbackAsync();
            return await RenderRoomsAsync(state, model, businessType);
        }

        var naming = SetupDefaults.ForBusinessType(businessType);
        var usedCodes = await _context.Rooms.Select(r => r.RoomCode).ToListAsync();
        var ids = new List<int>();
        var sort = 0;
        foreach (var unit in kept)
        {
            var type = existing.FirstOrDefault(e => e.Id == unit.Id);
            var isNew = type == null;
            if (type == null)
            {
                type = new RoomType { TenantId = _context.CurrentTenantId };
                _context.RoomTypes.Add(type);
            }

            var oldName = type.Name;
            var name = unit.Name.Trim();
            // Fiyat birimin tamamı içindir: standart kişi azami kişiyle birlikte yürür. Oda tipi girişinde standart kişi
            // ayrıca düşürülmüşse korunur (yalnız azami kişiyi aşmaz).
            var baseFollowsCapacity = isNew || type.BaseGuestCount >= type.Capacity;
            type.Name = name;
            type.SortOrder = sort++;
            type.Capacity = unit.Adults;
            type.BaseGuestCount = baseFollowsCapacity ? unit.Adults : Math.Min(type.BaseGuestCount, unit.Adults);
            type.MaxChildren = unit.Children;
            type.BasePrice = unit.Price!.Value;
            type.UpdatedAt = DateTime.UtcNow;

            var rooms = type.Rooms.OrderBy(r => r.Id).ToList();
            if (rooms.Count == 0)
            {
                var code = SetupDefaults.GenerateCodes(naming.CodePrefix, naming.FirstNumber, 1, usedCodes).FirstOrDefault()
                    ?? SetupDefaults.GenerateCodes("", 1, 1, usedCodes).First();
                usedCodes.Add(code);
                var room = new Room { RoomCode = code, Name = name, IsActive = true, RoomType = type };
                _context.Rooms.Add(room);
                rooms.Add(room);
            }
            else if (rooms.Count == 1)
            {
                // Birimin adı odanın da adıdır.
                rooms[0].Name = name;
            }
            else
            {
                // Oda tipi girişinden gelen çok odalı tip: oda sayısı değişmez; "{Tip} {n}" adları yeni adı izler.
                for (var i = 0; i < rooms.Count; i++)
                    if (rooms[i].Name == SetupDefaults.RoomName(oldName, i + 1)) rooms[i].Name = SetupDefaults.RoomName(name, i + 1);
            }

            foreach (var room in rooms) ApplyTypeToRoom(type, room);
            await _context.SaveChangesAsync();
            ids.Add(type.Id);
        }

        await transaction.CommitAsync();
        state.RoomTypeIds = ids;
        state.RoomsMode = SetupWizardState.UnitsMode;
        if (existing.Count != kept.Count || kept.Any(k => k.Id == 0)) state.Done.Remove(3);
        return await AfterSaveAsync(state, 2, nav);
    }

    private async Task ValidateUnitsAsync(SetupRoomTypesModel model, List<SetupUnitInput> kept, List<RoomType> existing)
    {
        if (kept.Count == 0) ModelState.AddModelError(string.Empty, "En az bir birim gerekli.");
        if (kept.Count > SetupDefaults.MaxUnits) ModelState.AddModelError(string.Empty, $"Sihirbazda en fazla {SetupDefaults.MaxUnits} birim açılabilir.");

        for (var i = 0; i < model.Units.Count; i++)
        {
            var u = model.Units[i];
            if (u.Remove) continue;
            var prefix = $"Units[{i}]";
            var label = string.IsNullOrWhiteSpace(u.Name) ? $"{i + 1}. birim" : $"'{u.Name.Trim()}'";
            if (u.Id != 0 && existing.All(e => e.Id != u.Id)) ModelState.AddModelError(prefix, "Birim bulunamadı. Sayfayı yenileyin.");
            if (string.IsNullOrWhiteSpace(u.Name)) ModelState.AddModelError($"{prefix}.Name", $"{label}: birim adı zorunludur.");
            if (u.Adults is < 1 or > 12) ModelState.AddModelError($"{prefix}.Adults", $"{label}: yetişkin sayısı 1 ile 12 arasında olmalıdır.");
            if (u.Children is < 0 or > 6) ModelState.AddModelError($"{prefix}.Children", $"{label}: çocuk sayısı 0 ile 6 arasında olmalıdır.");
            if (u.Price is null or <= 0) ModelState.AddModelError($"{prefix}.Price", $"{label}: gecelik fiyat 0'dan büyük olmalıdır.");
        }

        var names = kept.Where(u => !string.IsNullOrWhiteSpace(u.Name)).Select(u => u.Name.Trim()).ToList();
        if (names.Count != names.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            ModelState.AddModelError(string.Empty, "Birim adları birbirinden farklı olmalı.");
        var wizardIds = existing.Select(e => e.Id).ToList();
        var otherTypeNames = await _context.RoomTypes.Where(t => !wizardIds.Contains(t.Id)).Select(t => t.Name).ToListAsync();
        foreach (var clash in names.Where(n => otherTypeNames.Contains(n, StringComparer.OrdinalIgnoreCase)))
            ModelState.AddModelError(string.Empty, $"'{clash}' adında bir oda tipi zaten var.");
    }

    private void ValidateRoomTypes(SetupRoomTypesModel model, List<SetupRoomTypeInput> kept, List<RoomType> existing)
    {
        if (kept.Count == 0) ModelState.AddModelError(string.Empty, "En az bir oda tipi gerekli.");
        if (kept.Count > SetupDefaults.MaxRoomTypes) ModelState.AddModelError(string.Empty, $"Sihirbazda en fazla {SetupDefaults.MaxRoomTypes} oda tipi açılabilir.");

        for (var i = 0; i < model.Types.Count; i++)
        {
            var t = model.Types[i];
            if (t.Remove) continue;
            var prefix = $"Types[{i}]";
            var label = string.IsNullOrWhiteSpace(t.Name) ? $"{i + 1}. tip" : $"'{t.Name.Trim()}'";
            if (t.Id != 0 && existing.All(e => e.Id != t.Id)) ModelState.AddModelError(prefix, "Oda tipi bulunamadı. Sayfayı yenileyin.");
            if (string.IsNullOrWhiteSpace(t.Name)) ModelState.AddModelError($"{prefix}.Name", $"{label}: tip adı zorunludur.");
            if (t.Count is < 1 or > SetupDefaults.MaxRoomsPerType) ModelState.AddModelError($"{prefix}.Count", $"{label}: adet 1 ile {SetupDefaults.MaxRoomsPerType} arasında olmalıdır.");
            if (t.BaseGuestCount is < 1 or > 12) ModelState.AddModelError($"{prefix}.BaseGuestCount", $"{label}: standart kişi 1 ile 12 arasında olmalıdır.");
            if (t.Capacity is < 1 or > 12) ModelState.AddModelError($"{prefix}.Capacity", $"{label}: azami kişi 1 ile 12 arasında olmalıdır.");
            if (t.Capacity < t.BaseGuestCount) ModelState.AddModelError($"{prefix}.Capacity", $"{label}: azami kişi standart kişiden az olamaz.");
            if (t.MaxChildren is < 0 or > 6) ModelState.AddModelError($"{prefix}.MaxChildren", $"{label}: azami çocuk 0 ile 6 arasında olmalıdır.");
            if (t.AreaSqm is < 0 or > 2000) ModelState.AddModelError($"{prefix}.AreaSqm", $"{label}: alan 1 ile 2000 m² arasında olmalıdır.");
            if (t.FirstNumber is < 0 or > 99999) ModelState.AddModelError($"{prefix}.FirstNumber", $"{label}: ilk numara geçersiz.");
            if (!string.IsNullOrWhiteSpace(t.CodePrefix) && RoomCodeRules.Validate(t.CodePrefix.Trim() + "1") != null)
                ModelState.AddModelError($"{prefix}.CodePrefix", $"{label}: kod önekinde yalnız İngilizce harf, rakam, tire ve alt çizgi kullanılabilir.");
        }
    }

    private async Task ValidateNamesAndCodesAsync(SetupRoomTypesModel model, List<SetupRoomTypeInput> kept, List<RoomType> existing)
    {
        var names = kept.Where(t => !string.IsNullOrWhiteSpace(t.Name)).Select(t => t.Name.Trim()).ToList();
        if (names.Count != names.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            ModelState.AddModelError(string.Empty, "Oda tipi adları birbirinden farklı olmalı.");
        var wizardIds = existing.Select(e => e.Id).ToList();
        var otherTypeNames = await _context.RoomTypes.Where(t => !wizardIds.Contains(t.Id)).Select(t => t.Name).ToListAsync();
        foreach (var clash in names.Where(n => otherTypeNames.Contains(n, StringComparer.OrdinalIgnoreCase)))
            ModelState.AddModelError(string.Empty, $"'{clash}' adında bir oda tipi zaten var.");

        // Elle düzeltilen oda kodları: kural, benzersizlik (sihirbaz dışı odalar dahil).
        var editedRooms = kept.SelectMany(t => t.Rooms).ToList();
        var wizardRoomIds = existing.SelectMany(e => e.Rooms).Select(r => r.Id).ToHashSet();
        foreach (var room in editedRooms)
        {
            if (!wizardRoomIds.Contains(room.Id)) { ModelState.AddModelError(string.Empty, "Oda bulunamadı. Sayfayı yenileyin."); continue; }
            var error = RoomCodeRules.Validate(room.Code?.Trim());
            if (error != null) ModelState.AddModelError(string.Empty, $"{room.Code}: {error}");
            if (string.IsNullOrWhiteSpace(room.Name) || room.Name.Trim().Length > 100)
                ModelState.AddModelError(string.Empty, $"{room.Code}: oda adı zorunludur (en fazla 100 karakter).");
        }
        var codes = editedRooms.Select(r => (r.Code ?? "").Trim()).Where(c => c.Length > 0).ToList();
        if (codes.Count != codes.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            ModelState.AddModelError(string.Empty, "Oda kodları birbirinden farklı olmalı.");
        var otherCodes = await _context.Rooms.Where(r => !wizardRoomIds.Contains(r.Id)).Select(r => r.RoomCode).ToListAsync();
        foreach (var clash in codes.Where(c => otherCodes.Contains(c, StringComparer.OrdinalIgnoreCase)))
            ModelState.AddModelError(string.Empty, $"{clash} oda kodu zaten kullanılıyor.");
    }

    private async Task<bool> RemoveRoomsAsync(List<Room> rooms)
    {
        if (rooms.Count == 0) return true;
        var ids = rooms.Select(r => r.Id).ToList();
        if (await _context.Reservations.AnyAsync(r => ids.Contains(r.RoomId))) return false;
        foreach (var room in rooms)
        {
            foreach (var image in await _context.RoomImages.Where(i => i.RoomId == room.Id).ToListAsync())
            {
                _files.DeleteImage(image.FilePath);
                _context.RoomImages.Remove(image);
            }
            _context.RoomPricings.RemoveRange(await _context.RoomPricings.Where(p => p.RoomId == room.Id).ToListAsync());
            _context.Rooms.Remove(room);
        }
        return true;
    }

    private static void ApplyTypeToRoom(RoomType type, Room room)
    {
        room.Capacity = type.Capacity;
        room.BaseGuestCount = type.BaseGuestCount;
        room.MaxChildren = type.MaxChildren;
        room.BasePrice = type.BasePrice;
        room.ExtraGuestPrice = type.ExtraGuestPrice;
        room.AreaSqm = type.AreaSqm;
        room.BedLayout = type.BedLayout;
        room.ViewDescription = type.ViewDescription;
        room.PriceIncludesBreakfast = type.PriceIncludesBreakfast;
        room.UpdatedAt = DateTime.UtcNow;
    }

    // ------------------------------------------------------------------ 3 — fiyatlar

    private async Task<SetupPricesModel> LoadPricesAsync(SetupWizardState state)
    {
        var types = await WizardTypesAsync(state);
        var plan = await _context.RatePlans.AsNoTracking().FirstOrDefaultAsync(p => p.NonRefundable);
        return new SetupPricesModel
        {
            Types = types.Select(t => new SetupPriceInput
            {
                RoomTypeId = t.Id,
                Name = t.Name,
                BasePrice = t.BasePrice,
                ExtraGuestPrice = t.ExtraGuestPrice
            }).ToList(),
            AddNonRefundablePlan = plan != null,
            NonRefundableDiscountPercent = plan != null ? -plan.AdjustmentPercent : 10
        };
    }

    [HttpPost("Step/3")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SavePrices(SetupPricesModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (!state.IsDone(2)) return Redirect("/Setup/Step/2");
        model.Types ??= new();

        // Ek kişi ve kahvaltı ücreti 0 iken alan boş gösterilir; boş gönderilirse 0 sayılır (sayı hatası verilmez).
        foreach (var key in ModelState.Where(e => (e.Key.EndsWith(".ExtraGuestPrice", StringComparison.Ordinal))
                     && string.IsNullOrWhiteSpace(e.Value?.AttemptedValue))
                     .Select(e => e.Key).ToList())
            ModelState.Remove(key);

        var types = await WizardTypesAsync(state);
        for (var i = 0; i < model.Types.Count; i++)
        {
            var p = model.Types[i];
            var type = types.FirstOrDefault(t => t.Id == p.RoomTypeId);
            if (type == null) { ModelState.AddModelError(string.Empty, "Oda tipi bulunamadı. Sayfayı yenileyin."); continue; }
            p.Name = type.Name;
            if (p.BasePrice <= 0) ModelState.AddModelError($"Types[{i}].BasePrice", $"'{type.Name}': gecelik fiyat 0'dan büyük olmalıdır.");
            if (p.ExtraGuestPrice < 0) ModelState.AddModelError($"Types[{i}].ExtraGuestPrice", $"'{type.Name}': ek kişi ücreti negatif olamaz.");
            if (model.AddSeason && (p.SeasonPrice is null or <= 0))
                ModelState.AddModelError($"Types[{i}].SeasonPrice", $"'{type.Name}': sezon fiyatı girilmeli.");
        }
        if (types.Any(t => model.Types.All(p => p.RoomTypeId != t.Id)))
            ModelState.AddModelError(string.Empty, "Her oda tipi için fiyat girilmeli.");
        if (model.AddSeason)
        {
            if (model.SeasonStart == null || model.SeasonEnd == null)
                ModelState.AddModelError(nameof(model.SeasonStart), "Sezon başlangıç ve bitiş tarihi girilmeli.");
            else if (model.SeasonEnd.Value.Date < model.SeasonStart.Value.Date)
                ModelState.AddModelError(nameof(model.SeasonEnd), "Sezon bitişi başlangıçtan önce olamaz.");
        }
        if (model.AddNonRefundablePlan && model.NonRefundableDiscountPercent is < 1 or > 90)
            ModelState.AddModelError(nameof(model.NonRefundableDiscountPercent), "İade edilmez indirimi %1 ile %90 arasında olmalıdır.");

        if (!ModelState.IsValid) return await RenderStepAsync(3, state, model);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        foreach (var p in model.Types)
        {
            var type = types.First(t => t.Id == p.RoomTypeId);
            type.BasePrice = p.BasePrice;
            type.ExtraGuestPrice = p.ExtraGuestPrice;
            type.UpdatedAt = DateTime.UtcNow;
            foreach (var room in type.Rooms)
            {
                ApplyTypeToRoom(type, room);
            }

            if (model.AddSeason)
            {
                var start = model.SeasonStart!.Value.Date;
                var end = model.SeasonEnd!.Value.Date;
                var roomIds = type.Rooms.Select(r => r.Id).ToList();
                // Aynı aralık yeniden kaydedilirse kopya açılmaz.
                _context.RoomPricings.RemoveRange(await _context.RoomPricings
                    .Where(x => roomIds.Contains(x.RoomId) && x.StartDate == start && x.EndDate == end).ToListAsync());
                foreach (var room in type.Rooms)
                    _context.RoomPricings.Add(new RoomPricing
                    {
                        RoomId = room.Id, StartDate = start, EndDate = end, Price = p.SeasonPrice!.Value,
                        SeasonName = string.IsNullOrWhiteSpace(model.SeasonName) ? "Sezon" : model.SeasonName.Trim()
                    });
            }
        }

        var plan = await _context.RatePlans.FirstOrDefaultAsync(x => x.NonRefundable);
        if (model.AddNonRefundablePlan)
        {
            if (plan == null)
            {
                plan = new RatePlan { Name = "İade edilmez", NonRefundable = true, IsActive = true, SortOrder = 10 };
                _context.RatePlans.Add(plan);
            }
            plan.AdjustmentPercent = -model.NonRefundableDiscountPercent;
            plan.IsActive = true;
        }

        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return await AfterSaveAsync(state, 3, nav);
    }

    // ------------------------------------------------------------------ 4 — kurallar, vergi, iptal ve ön ödeme

    private static SetupRulesModel LoadRules(IReadOnlyDictionary<string, string?> values)
    {
        var stay = StayPolicy.FromSettings(values);
        var tax = TaxPolicy.FromSettings(values);
        var child = ChildPolicy.FromSettings(values);
        bool HasKey(string key) => values.ContainsKey(key) && !string.IsNullOrWhiteSpace(values[key]);
        return new SetupRulesModel
        {
            CheckInTime = stay.CheckInText,
            CheckOutTime = stay.CheckOutText,
            PetsPolicy = StayPolicy.FormatFlag(stay.PetsAllowed),
            SmokingPolicy = StayPolicy.FormatFlag(stay.SmokingAllowed),
            // Oran hiç girilmediyse öneri gelir; sahip "kontrol ettim" ile onaylar.
            VatRate = HasKey(TaxPolicy.VatRateKey) ? values[TaxPolicy.VatRateKey] : "10",
            AccommodationRate = HasKey(TaxPolicy.AccommodationRateKey) ? values[TaxPolicy.AccommodationRateKey] : "2",
            TaxBreakdownEnabled = tax.Enabled,
            RatesConfirmed = SitePublication.IsTrue(values.GetValueOrDefault(SetupWizardState.RulesConfirmedKey)),
            IdentityRequired = GuestIdentity.IsRequiredSetting(values),
            FreeCancellationDays = CancellationPolicySettings.DefaultFreeDays(values),
            PrepaymentNights = CancellationPolicySettings.DefaultPrepaymentNights(values),
            NoShowMaxNights = CancellationPolicySettings.Group(values).NoShowMaxNights,
            CancellationNote = CancellationPolicySettings.ExtraNote(values),
            ChildBands = Enumerable.Range(0, child.Bands.Count).Select(child.DescribeBandTr).ToList()
        };
    }

    [HttpPost("Step/4")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveRules(SetupRulesModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();

        var checkIn = StayPolicy.ParseTime(model.CheckInTime);
        var checkOut = StayPolicy.ParseTime(model.CheckOutTime);
        if (checkIn == null) ModelState.AddModelError(nameof(model.CheckInTime), "Giriş saati SS:dd biçiminde olmalıdır.");
        if (checkOut == null) ModelState.AddModelError(nameof(model.CheckOutTime), "Çıkış saati SS:dd biçiminde olmalıdır.");
        var pets = StayPolicy.ParseFlag(model.PetsPolicy);
        var smoking = StayPolicy.ParseFlag(model.SmokingPolicy);
        if (pets == null) ModelState.AddModelError(nameof(model.PetsPolicy), "Evcil hayvan kuralını seçin.");
        if (smoking == null) ModelState.AddModelError(nameof(model.SmokingPolicy), "Sigara kuralını seçin.");

        decimal? Rate(string? v) => string.IsNullOrWhiteSpace(v) ? 0 : TaxPolicy.ParseRate(v);
        var vat = Rate(model.VatRate);
        var accommodation = Rate(model.AccommodationRate);
        if (vat == null) ModelState.AddModelError(nameof(model.VatRate), "KDV oranı 0 ile 100 arasında olmalıdır.");
        if (accommodation == null) ModelState.AddModelError(nameof(model.AccommodationRate), "Konaklama vergisi oranı 0 ile 100 arasında olmalıdır.");
        if (model.TaxBreakdownEnabled && vat == 0 && accommodation == 0)
            ModelState.AddModelError(nameof(model.TaxBreakdownEnabled), "Vergi dökümünü göstermek için en az bir oran girin.");
        if (!model.RatesConfirmed)
            ModelState.AddModelError(nameof(model.RatesConfirmed), "Vergi oranlarını kontrol ettiğinizi onaylayın.");

        if (model.FreeCancellationDays is < 0 or > 365) ModelState.AddModelError(nameof(model.FreeCancellationDays), "Ücretsiz iptal süresi 0 ile 365 gün arasında olmalıdır.");
        if (model.PrepaymentNights is < 0 or > 30) ModelState.AddModelError(nameof(model.PrepaymentNights), "Ön ödeme 0 ile 30 gece arasında olmalıdır.");
        if (model.NoShowMaxNights is < 0 or > 30) ModelState.AddModelError(nameof(model.NoShowMaxNights), "No-show en fazla 0 ile 30 gece arasında olmalıdır.");

        if (!ModelState.IsValid)
        {
            model.ChildBands = LoadRules(await _settings.GetAllAsync()).ChildBands;
            return await RenderStepAsync(4, state, model);
        }

        await Set(StayPolicy.CheckInTimeKey, StayPolicy.FormatTime(checkIn!.Value));
        await Set(StayPolicy.CheckOutTimeKey, StayPolicy.FormatTime(checkOut!.Value));
        await Set(StayPolicy.PetsKey, StayPolicy.FormatFlag(pets));
        await Set(StayPolicy.SmokingKey, StayPolicy.FormatFlag(smoking));
        await Set(TaxPolicy.VatRateKey, TaxPolicy.FormatRate(vat!.Value));
        await Set(TaxPolicy.AccommodationRateKey, TaxPolicy.FormatRate(accommodation!.Value));
        await Set(TaxPolicy.EnabledKey, model.TaxBreakdownEnabled ? "true" : "false");
        await Set(GuestIdentity.RequiredKey, model.IdentityRequired ? "true" : null);
        await Set(CancellationPolicySettings.DefaultFreeDaysKey, model.FreeCancellationDays.ToString(CultureInfo.InvariantCulture));
        await Set(CancellationPolicySettings.DefaultPrepaymentNightsKey, model.PrepaymentNights.ToString(CultureInfo.InvariantCulture));
        await Set(CancellationPolicySettings.NoShowMaxNightsKey, model.NoShowMaxNights.ToString(CultureInfo.InvariantCulture));
        await Set(CancellationPolicySettings.ExtraNoteKey, Text(model.CancellationNote));
        if (string.IsNullOrWhiteSpace(await _settings.GetValueAsync(ChildPolicy.BandsKey)))
            await Set(ChildPolicy.BandsKey, ChildPolicy.Default.Serialize());
        await Set(SetupWizardState.RulesConfirmedKey, "true");

        return await AfterSaveAsync(state, 4, nav);
    }

    /// <summary>Misafirin göreceği iptal ve ön ödeme cümlesi (4. adım önizlemesi).</summary>
    public static string CancellationPreview(int freeDays, int prepaymentNights) =>
        (freeDays > 0 ? $"Girişten {freeDays} gün öncesine kadar ücretsiz iptal." : "Ücretsiz iptal yoktur.")
        + (prepaymentNights > 0 ? $" Rezervasyonda {prepaymentNights} gecelik ön ödeme alınır." : " Ön ödeme alınmaz.");

    // ------------------------------------------------------------------ 5 — ödeme yöntemleri ve süre aşımları

    private async Task<SetupPaymentModel> LoadPaymentAsync(IReadOnlyDictionary<string, string?> values)
    {
        string? V(string key) => values.GetValueOrDefault(key);
        int Int(string key, int fallback) => int.TryParse(V(key), out var v) && v > 0 ? v : fallback;
        return new SetupPaymentModel
        {
            BankName = V("payment_bank_name"),
            BankAccountHolder = V("payment_bank_account_holder"),
            BankIban = V("payment_bank_iban"),
            PayAtHotelEnabled = SitePublication.IsTrue(V(PaymentMethods.PayAtHotelSettingKey)),
            WesternUnionReceiverName = V("payment_wu_receiver_name"),
            WesternUnionReceiverCountry = V("payment_wu_receiver_country"),
            CreditCardMinutes = Int("reservation_timeout_creditcard_minutes", 30),
            BankTransferHours = Int("reservation_timeout_banktransfer_hours", 2),
            WesternUnionHours = Int("reservation_timeout_westernunion_hours", 6),
            ExchangeRatesEnabled = SitePublication.IsTrue(V("guest_exchange_rates_enabled")),
            OnlinePaymentGranted = SitePublication.IsTrue(V(ModuleKeys.ToSettingKey(ModuleKeys.OnlinePayment))),
            OnlinePaymentReady = await _onlinePayment.IsAvailableAsync(),
            IsPremium = await PackageNameAsync() == TenantPackages.Premium
        };
    }

    [HttpPost("Step/5")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SavePayment(SetupPaymentModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();

        var bankGiven = !string.IsNullOrWhiteSpace(model.BankIban) || !string.IsNullOrWhiteSpace(model.BankName)
            || !string.IsNullOrWhiteSpace(model.BankAccountHolder);
        if (bankGiven)
        {
            if (IbanRules.Validate(model.BankIban) is { } ibanError) ModelState.AddModelError(nameof(model.BankIban), ibanError);
            if (string.IsNullOrWhiteSpace(model.BankName)) ModelState.AddModelError(nameof(model.BankName), "Banka adı zorunludur.");
            if (string.IsNullOrWhiteSpace(model.BankAccountHolder)) ModelState.AddModelError(nameof(model.BankAccountHolder), "Hesap sahibi zorunludur.");
        }
        if (model.CreditCardMinutes is < 5 or > 1440) ModelState.AddModelError(nameof(model.CreditCardMinutes), "Kart süre aşımı 5 ile 1440 dakika arasında olmalıdır.");
        if (model.BankTransferHours is < 1 or > 168) ModelState.AddModelError(nameof(model.BankTransferHours), "Havale süre aşımı 1 ile 168 saat arasında olmalıdır.");
        if (model.WesternUnionHours is < 1 or > 168) ModelState.AddModelError(nameof(model.WesternUnionHours), "Western Union süre aşımı 1 ile 168 saat arasında olmalıdır.");

        if (!ModelState.IsValid)
        {
            var display = await LoadPaymentAsync(await _settings.GetAllAsync());
            model.OnlinePaymentGranted = display.OnlinePaymentGranted;
            model.OnlinePaymentReady = display.OnlinePaymentReady;
            model.IsPremium = display.IsPremium;
            return await RenderStepAsync(5, state, model);
        }

        await Set("payment_bank_name", Text(model.BankName));
        await Set("payment_bank_account_holder", Text(model.BankAccountHolder));
        await Set("payment_bank_iban", bankGiven ? IbanRules.Format(model.BankIban) : null);
        await Set(PaymentMethods.PayAtHotelSettingKey, model.PayAtHotelEnabled ? "true" : "false");
        await Set("payment_wu_receiver_name", Text(model.WesternUnionReceiverName));
        await Set("payment_wu_receiver_country", Text(model.WesternUnionReceiverCountry));
        await Set("reservation_timeout_creditcard_minutes", model.CreditCardMinutes.ToString(CultureInfo.InvariantCulture));
        await Set("reservation_timeout_banktransfer_hours", model.BankTransferHours.ToString(CultureInfo.InvariantCulture));
        await Set("reservation_timeout_westernunion_hours", model.WesternUnionHours.ToString(CultureInfo.InvariantCulture));
        // Pilot kuralı: tahsilat yalnız Türk Lirası; döviz yalnız yaklaşık gösterim.
        await Set("default_currency", "TRY");
        await Set("exchange_rates_enabled", model.ExchangeRatesEnabled ? "true" : "false");
        await Set("guest_exchange_rates_enabled", model.ExchangeRatesEnabled ? "true" : "false");

        return await AfterSaveAsync(state, 5, nav);
    }

    // ------------------------------------------------------------------ 6 — diller ve içerik

    private async Task<List<Language>> ExtraLanguagesAsync() =>
        await _context.Languages.Where(l => !l.IsDefault && (l.IsActive || !_tenantHosting)).OrderBy(l => l.DisplayOrder).ToListAsync();

    private async Task<SetupContentModel> LoadContentAsync(SetupWizardState state, IReadOnlyDictionary<string, string?> values)
    {
        var types = await WizardTypesAsync(state);
        var languages = await ExtraLanguagesAsync();
        var siteLanguages = SiteLanguages.Parse(values.GetValueOrDefault(SiteLanguages.SettingKey));
        return new SetupContentModel
        {
            Languages = languages.Select(l => new SetupLanguageInput
            {
                Code = l.Code,
                Name = l.Name,
                // İlk açılışta İngilizce açık, Arapça ve diğerleri kapalı gelir.
                Enabled = siteLanguages == null ? l.Code == "en" : siteLanguages.Contains(l.Code),
                TypeNames = types.Select(t => new SetupTypeNameInput
                {
                    RoomTypeId = t.Id,
                    TurkishName = t.Name,
                    Name = t.Translations.FirstOrDefault(x => x.LanguageId == l.Id)?.Name,
                    Description = t.Rooms.OrderBy(r => r.Id).FirstOrDefault()?.Translations.FirstOrDefault(x => x.LanguageId == l.Id)?.Description
                }).ToList()
            }).ToList(),
            Tagline = values.GetValueOrDefault("site_tagline"),
            FooterText = values.GetValueOrDefault("footer_text"),
            MetaDescription = values.GetValueOrDefault("meta_description_tr")
        };
    }

    [HttpPost("Step/6")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveContent(SetupContentModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (nav == "skip")
        {
            // Atlanırsa site yalnız Türkçe açılır (Arapça/İngilizce kendiliğinden açılmaz).
            if (string.IsNullOrWhiteSpace(await _settings.GetValueAsync(SiteLanguages.SettingKey)))
                await Set(SiteLanguages.SettingKey, SiteLanguages.Serialize("tr", []));
            return (await SkipAsync(state, 6, nav))!;
        }
        model.Languages ??= new();

        var languages = await ExtraLanguagesAsync();
        var types = await WizardTypesAsync(state);
        for (var i = 0; i < model.Languages.Count; i++)
        {
            var input = model.Languages[i];
            var language = languages.FirstOrDefault(l => l.Code == input.Code);
            if (language == null) { ModelState.AddModelError(string.Empty, "Dil bulunamadı. Sayfayı yenileyin."); continue; }
            input.Name = language.Name;
            foreach (var typeName in input.TypeNames)
                typeName.TurkishName = types.FirstOrDefault(t => t.Id == typeName.RoomTypeId)?.Name ?? typeName.TurkishName;
            if (!input.Enabled) continue;
            foreach (var type in types)
            {
                var name = input.TypeNames.FirstOrDefault(n => n.RoomTypeId == type.Id)?.Name;
                if (string.IsNullOrWhiteSpace(name))
                    ModelState.AddModelError(string.Empty, $"{language.Name}: '{type.Name}' tipinin adı gerekli (dili kapatabilir ya da sonra panelde çevirebilirsiniz).");
            }
        }
        if (!ModelState.IsValid) return await RenderStepAsync(6, state, model);

        await using var transaction = await _context.Database.BeginTransactionAsync();
        foreach (var input in model.Languages)
        {
            var language = languages.First(l => l.Code == input.Code);
            foreach (var type in types)
            {
                var given = input.TypeNames.FirstOrDefault(n => n.RoomTypeId == type.Id);
                var name = Text(given?.Name);
                var description = Text(given?.Description);
                if (name == null && description == null) continue;

                var row = type.Translations.FirstOrDefault(t => t.LanguageId == language.Id);
                if (row == null && name != null)
                {
                    row = new RoomTypeTranslation { TenantId = _context.CurrentTenantId, LanguageId = language.Id };
                    type.Translations.Add(row);
                }
                if (row != null && name != null)
                {
                    row.Name = name;
                    row.UpdatedAt = DateTime.UtcNow;
                }

                // Oda çevirisi: "{Tip} {n}" biçimindeki oda adı dilde de aynı kalıpla, açıklama tipin açıklamasıyla.
                var ordinal = 0;
                foreach (var room in type.Rooms.OrderBy(r => r.Id))
                {
                    ordinal++;
                    var roomRow = room.Translations.FirstOrDefault(t => t.LanguageId == language.Id);
                    if (roomRow == null)
                    {
                        roomRow = new RoomTranslation { TenantId = _context.CurrentTenantId, LanguageId = language.Id, Name = string.Empty };
                        room.Translations.Add(roomRow);
                    }
                    if (name != null && room.Name == SetupDefaults.RoomName(type.Name, ordinal))
                        roomRow.Name = SetupDefaults.RoomName(name, ordinal);
                    // "Her birim ayrı": odanın adı tipin adıdır; çevirisi de tipin çevirisidir.
                    else if (name != null && room.Name == type.Name)
                        roomRow.Name = name;
                    if (description != null) roomRow.Description = description;
                    roomRow.UpdatedAt = DateTime.UtcNow;
                }
            }
        }
        await _context.SaveChangesAsync();

        var enabled = model.Languages.Where(l => l.Enabled).Select(l => l.Code).ToList();
        if (!_tenantHosting)
        {
            // Tek kiracılı mod: dil satırları bu kurulumundur; seçim global satırlara da uygulanır.
            foreach (var language in await _context.Languages.ToListAsync())
                language.IsActive = language.IsDefault || enabled.Contains(language.Code);
            await _context.SaveChangesAsync();
        }
        await transaction.CommitAsync();

        await Set(SiteLanguages.SettingKey, SiteLanguages.Serialize("tr", enabled));
        await Set("site_tagline", Text(model.Tagline));
        await Set("footer_text", Text(model.FooterText));
        await Set("meta_description_tr", Text(model.MetaDescription));

        return await AfterSaveAsync(state, 6, nav);
    }

    // ------------------------------------------------------------------ 7 — görseller

    private async Task<SetupImagesModel> LoadImagesAsync(SetupWizardState state, IReadOnlyDictionary<string, string?> values)
    {
        var types = await WizardTypesAsync(state);
        var firstRoomIds = types.Select(t => t.Rooms.OrderBy(r => r.Id).FirstOrDefault()?.Id ?? 0).ToList();
        var images = await _context.RoomImages.AsNoTracking()
            .Where(i => firstRoomIds.Contains(i.RoomId) && !i.IsVideo)
            .OrderBy(i => i.DisplayOrder)
            .Select(i => new { i.RoomId, i.FilePath, i.IsCover })
            .ToListAsync();
        var theme = ThemeSettings.Resolve(values);
        return new SetupImagesModel
        {
            ThemeId = theme.Id,
            ThemePaletteId = theme.Palette?.Id ?? ThemeCatalog.DefaultPaletteOf(theme.Theme).Id,
            ThemeColorPrimary = theme.Light.Primary,
            ThemeColorAccent = theme.Light.Accent,
            LogoUrl = values.GetValueOrDefault("logo_url"),
            FaviconUrl = values.GetValueOrDefault("favicon_url"),
            HeroSlides = HeroSlides.FromSettings(values),
            TypePhotos = types.Select((t, i) => new SetupTypePhotos
            {
                RoomTypeId = t.Id,
                Name = t.Name,
                PhotoCount = images.Count(x => x.RoomId == firstRoomIds[i]),
                CoverPath = images.FirstOrDefault(x => x.RoomId == firstRoomIds[i] && x.IsCover)?.FilePath
                    ?? images.FirstOrDefault(x => x.RoomId == firstRoomIds[i])?.FilePath
            }).ToList()
        };
    }

    [HttpPost("Step/7")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveImages(SetupImagesModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (await SkipAsync(state, 7, nav) is { } skipped) return skipped;

        var theme = ThemeCatalog.Find(model.ThemeId);
        if (theme == null) ModelState.AddModelError(nameof(model.ThemeId), "Listedeki temalardan birini seçin.");
        // Renk takımı boş gelirse temanın varsayılan takımı (aynı kimlik); dolu ise katalogda olmalı.
        var palette = string.IsNullOrWhiteSpace(model.ThemePaletteId)
            ? (theme == null ? null : ThemeCatalog.DefaultPaletteOf(theme))
            : ThemeCatalog.FindPalette(model.ThemePaletteId);
        if (palette == null && !string.IsNullOrWhiteSpace(model.ThemePaletteId))
            ModelState.AddModelError(nameof(model.ThemePaletteId), "Listedeki renk takımlarından birini seçin.");
        if (!IsHexColor(model.ThemeColorPrimary)) ModelState.AddModelError(nameof(model.ThemeColorPrimary), "Ana marka rengi #RRGGBB biçiminde olmalıdır.");
        if (!IsHexColor(model.ThemeColorAccent)) ModelState.AddModelError(nameof(model.ThemeColorAccent), "Vurgu rengi #RRGGBB biçiminde olmalıdır.");
        if (!ModelState.IsValid) return await RenderStepAsync(7, state, model);

        // Seçilen temanın bütün değerleri (theme_id, fontlar, köşeler, yerleşim), üzerine renk takımının 7 rengi, kimliği
        // ve modu (THEME_PALETTES §2); ana ve vurgu rengi otelin seçimidir (THEME_REDESIGN §7).
        foreach (var (key, value) in ThemeSettings.ValuesOf(theme!))
            await Set(key, value);
        foreach (var (key, value) in ThemeSettings.ValuesOf(palette!))
            await Set(key, value);
        await Set(ThemeCatalog.KeyPrimary, model.ThemeColorPrimary.Trim().ToUpperInvariant());
        await Set(ThemeCatalog.KeyAccent, model.ThemeColorAccent.Trim().ToUpperInvariant());
        return await AfterSaveAsync(state, 7, nav);
    }

    /// <summary>Görseller dosya dosya, ayrı isteklerle yüklenir (tek büyük form isteğinin boyut sınırına takılmaz).</summary>
    [HttpPost("Upload")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(UploadLimits.MaximumRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = UploadLimits.MaximumRequestBytes)]
    public async Task<IActionResult> Upload(string kind, int? roomTypeId, List<IFormFile>? files)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (!state.CanOpen(7)) return Redirect("/Setup");

        files = (files ?? new()).Where(f => f is { Length: > 0 }).ToList();
        if (files.Count == 0)
        {
            TempData["SetupError"] = "Lütfen bir dosya seçin.";
            return Redirect("/Setup/Step/7");
        }
        if (files.Sum(f => f.Length) > UploadLimits.MaximumBatchBytes)
        {
            TempData["SetupError"] = UploadLimits.BatchTooLargeMessage;
            return Redirect("/Setup/Step/7");
        }

        switch (kind)
        {
            case "logo":
            case "favicon":
            {
                var path = await UploadImageAsync(files[0], BrandFolder);
                if (path != null) await Set(kind == "logo" ? "logo_url" : "favicon_url", path);
                break;
            }
            case "hero":
            {
                var slides = HeroSlides.FromSettings(await _settings.GetAllAsync());
                foreach (var file in files)
                {
                    if (slides.Count >= HeroSlides.MaxSlides)
                    {
                        TempData["SetupError"] = $"En fazla {HeroSlides.MaxSlides} kapak görseli yüklenebilir.";
                        break;
                    }
                    var path = await UploadImageAsync(file, SiteFolder);
                    if (path != null) slides.Add(path);
                }
                await Set(HeroSlides.SettingKey, HeroSlides.Serialize(slides));
                break;
            }
            case "room":
            {
                var type = (await WizardTypesAsync(state)).FirstOrDefault(t => t.Id == roomTypeId);
                if (type == null) return Redirect("/Setup/Step/7");
                // Oda tipinin fotoğrafları tipin her odasına eklenir (her odanın kendi kopyası: bir odadan silinen
                // fotoğraf diğerlerini bozmaz).
                foreach (var file in files)
                {
                    if (!_files.IsValidImage(file.FileName, file.Length))
                    {
                        TempData["SetupError"] = $"{file.FileName}: JPG, PNG veya WEBP olmalı ve 10 MB'ı aşmamalı.";
                        continue;
                    }
                    using var buffer = new MemoryStream();
                    await file.CopyToAsync(buffer);
                    foreach (var room in type.Rooms.OrderBy(r => r.Id))
                    {
                        buffer.Position = 0;
                        using var copy = new MemoryStream(buffer.ToArray(), writable: false);
                        var (ok, error, _) = await _roomImages.UploadImagesAsync(room.Id,
                            [new ImageUploadItem { Stream = copy, FileName = file.FileName, FileSize = file.Length }]);
                        if (!ok) { TempData["SetupError"] = error; break; }
                    }
                }
                break;
            }
            default:
                return BadRequest();
        }

        return Redirect("/Setup/Step/7");
    }

    private async Task<string?> UploadImageAsync(IFormFile file, string folder)
    {
        if (!_files.IsValidImage(file.FileName, file.Length))
        {
            TempData["SetupError"] = $"{file.FileName}: JPG, PNG veya WEBP olmalı ve 10 MB'ı aşmamalı.";
            return null;
        }
        await using var stream = file.OpenReadStream();
        try { return (await _files.UploadImageAsync(stream, file.FileName, folder)).FilePath; }
        catch (ArgumentException ex)
        {
            TempData["SetupError"] = $"{file.FileName}: {IVA.HotelManagement.Infrastructure.Services.FileUploadService.RejectionMessage(ex)}";
            return null;
        }
    }

    // ------------------------------------------------------------------ 8 — yasal bilgiler

    private static SetupLegalModel LoadLegal(IReadOnlyDictionary<string, string?> values) => new()
    {
        CompanyTitle = values.GetValueOrDefault(SiteBranding.CompanyTitleKey),
        Mersis = values.GetValueOrDefault("legal_mersis"),
        Kep = values.GetValueOrDefault("legal_kep"),
        TradeRegistry = values.GetValueOrDefault("legal_trade_registry"),
        LegalPreview = string.Join("\n", new[]
        {
            "Satıcı: " + (values.GetValueOrDefault(SiteBranding.CompanyTitleKey) is { Length: > 0 } title ? title : "—"),
            "Adres: " + (values.GetValueOrDefault("contact_address") ?? "—"),
            "Telefon: " + (values.GetValueOrDefault("contact_phone") ?? "—"),
            "E-posta: " + (values.GetValueOrDefault("contact_email") ?? "—")
        })
    };

    [HttpPost("Step/8")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveLegal(SetupLegalModel model, string? nav)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (await SkipAsync(state, 8, nav) is { } skipped) return skipped;

        if (string.IsNullOrWhiteSpace(model.CompanyTitle))
            ModelState.AddModelError(nameof(model.CompanyTitle), "Ticari ünvan zorunludur (yayın için gerekli). Şimdi bilmiyorsanız adımı atlayabilirsiniz.");
        if (!ModelState.IsValid)
        {
            model.LegalPreview = LoadLegal(await _settings.GetAllAsync()).LegalPreview;
            return await RenderStepAsync(8, state, model);
        }

        await Set(SiteBranding.CompanyTitleKey, model.CompanyTitle!.Trim());
        await Set("legal_mersis", (model.Mersis ?? "").Trim());
        await Set("legal_kep", (model.Kep ?? "").Trim());
        await Set("legal_trade_registry", (model.TradeRegistry ?? "").Trim());
        return await AfterSaveAsync(state, 8, nav);
    }

    // ------------------------------------------------------------------ 9 — özet ve yayın

    [HttpPost("Finish")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Finish(string? mode)
    {
        if (await GuardAsync() is { } blocked) return blocked;
        var state = await LoadStateAsync();
        if (!state.AllStepsBeforeSummaryDone) return Redirect("/Setup");

        var publish = mode == "publish";
        if (publish && !(await _readiness.EvaluateAsync()).CanPublish)
        {
            ModelState.AddModelError(string.Empty, "Site yayınlanamadı: yayın için gerekli maddeler eksik. Paneli açıp sonra yayınlayabilirsiniz.");
            return await RenderStepAsync(SetupWizardState.LastStep, state);
        }

        if (string.IsNullOrWhiteSpace(await _settings.GetValueAsync("ical_sync_enabled")))
            await Set("ical_sync_enabled", "false");
        await Set(SitePublication.PublishedKey, publish ? "true" : "false");
        if (publish) await Set(SitePublication.PublishedAtKey, DateTime.UtcNow.ToString("O"));
        await Set("setup_completed_at", DateTime.UtcNow.ToString("O"));
        state.MarkDone(SetupWizardState.LastStep);
        await SaveStateAsync(state);
        await Set(SitePublication.SetupCompletedKey, "true");

        TempData["SuccessMessage"] = publish
            ? "Kurulum tamamlandı ve siteniz yayında. Yönetim paneline hoş geldiniz."
            : "Kurulum tamamlandı. Siteniz henüz yayında değil; eksikleri tamamlayıp Web Sitesi → Yayın Durumu ekranından yayınlayabilirsiniz.";
        return Redirect("/Admin/Dashboard");
    }

    // ------------------------------------------------------------------ yardımcılar

    private Task Set(string key, string? value) => _settings.SetValueAsync(key, value);

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool IsHexColor(string? value) => ThemeContrast.IsHex(value?.Trim());
}
