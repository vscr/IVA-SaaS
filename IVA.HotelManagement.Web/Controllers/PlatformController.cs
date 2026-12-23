using System.Security.Claims;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers;

// Platform (super-admin) console. Operates on the global tenant catalog and is limited to configured
// platform owners; independent of tenant admin screens. Multi-tenant hosting stays gated.
[Authorize]
[PlatformOwner]
[ServiceFilter(typeof(ChannelSupportAuditFilter))]
[Route("Platform")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformController(TenantCatalogService catalog, TenantOnboardingService onboarding,
    ChannexActivationService channex, TenantPaymentCredentialService? paymentCredentials = null,
    TenantDeletionService? deletion = null, TenantDemoNoticeService? demoNotice = null, TenantVisionKeyService? vision = null,
    TenantExchangeRateKeyService? exchangeRates = null, ChannelSupportOverview? channelSupport = null) : Controller
{
    // ---- Hotels list ----
    [HttpGet("")]
    public async Task<IActionResult> Index(string? q, string? status, string? kind, CancellationToken ct)
    {
        var tenants = await catalog.ListAsync(ct);
        var model = new PlatformListViewModel
        {
            Query = q?.Trim(),
            Status = status is "active" or "draft" ? status : "",
            Kind = kind is "live" or "demo" ? kind : "",
            Total = tenants.Count,
            Active = tenants.Count(t => t.IsActive),
            Draft = tenants.Count(t => !t.IsActive),
            Live = tenants.Count(t => t.Kind == TenantKind.Live),
            Demo = tenants.Count(t => t.Kind == TenantKind.Demo),
            Unverified = tenants.SelectMany(t => t.Domains).Count(d => d.VerifiedAt == null),
        };

        IEnumerable<Tenant> filtered = tenants;
        if (model.Status == "active") filtered = filtered.Where(t => t.IsActive);
        else if (model.Status == "draft") filtered = filtered.Where(t => !t.IsActive);
        if (model.Kind == "live") filtered = filtered.Where(t => t.Kind == TenantKind.Live);
        else if (model.Kind == "demo") filtered = filtered.Where(t => t.Kind == TenantKind.Demo);
        if (!string.IsNullOrEmpty(model.Query))
        {
            var q2 = model.Query.ToLowerInvariant();
            filtered = filtered.Where(t =>
                t.Name.ToLowerInvariant().Contains(q2) ||
                t.Slug.ToLowerInvariant().Contains(q2) ||
                t.Domains.Any(d => d.Host.ToLowerInvariant().Contains(q2)));
        }

        var hotels = filtered.OrderBy(t => t.Name).ToList();
        var channexTenantIds = hotels.Where(t => t.IsActive && t.ChannexWebhookEnabled
            && ModuleKeys.ReadAllowed(t.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex)).Select(t => t.Id).ToArray();
        var outages = channexTenantIds.Length == 0 ? null : await channex.GetOutagesAsync(channexTenantIds, ct);
        var channelProblems = channelSupport == null ? [] : await channelSupport.ProblemsAsync(hotels.Select(t => t.Id), ct);
        model.Rows = hotels.Select(t =>
        {
            var domain = t.Domains.FirstOrDefault();
            var ownerMember = t.Memberships.FirstOrDefault(m => m.Role == TenantRole.Owner);
            return new PlatformListViewModel.Row
            {
                Id = t.Id, Name = t.Name, Slug = t.Slug,
                HasDomain = domain != null, Domain = domain?.Host, DomainVerified = domain?.VerifiedAt != null,
                OwnerEmail = ownerMember?.User?.Email ?? ownerMember?.User?.UserName,
                Package = TenantPackages.Resolve(t.PackageName, ModuleKeys.ReadAllowed(t.AllowedModulesJson)), IsActive = t.IsActive,
                HotelKind = t.Kind,
                ChannelProblem = channelProblems.Contains(t.Id),
                ChannexOutage = outages?.GetValueOrDefault(t.Id),
                CanOpen = t.IsActive && domain?.VerifiedAt != null,
                SiteUrl = domain != null ? TenantUrl(domain.Host, "/") : null,
                PanelUrl = domain != null ? TenantUrl(domain.Host, "/Admin/Dashboard") : null
            };
        }).ToList();

        return View("~/Views/Platform/Index.cshtml", model);
    }

    // ---- Create a hotel (separate page) ----
    // A refused create returns to GET /Platform/New (Post/Redirect/Get): the typed values (never the password) and the
    // existing-account warning travel in TempData, so the page is not drawn at /Platform/Create and F5 does not resubmit.
    public const string NewHotelDraftKey = "PlatformNewHotelDraft";
    // After a create the next step is the address (add, verify, activate).
    public const string NewHotelNextSection = "adres";
    public sealed record NewHotelDraft(string? Slug, string? Name, string? OwnerEmail, string? OwnerFullName, string? Kind,
        string Error, string? ExistingEmail = null, List<TenantOnboardingService.LinkedHotel>? OtherHotels = null,
        bool PasswordProvided = false);

    [HttpGet("New")]
    public IActionResult New()
    {
        if (FormDraft.Take<NewHotelDraft>(TempData, NewHotelDraftKey)?.Form is { } draft)
        {
            ViewBag.Error = draft.Error;
            ViewBag.Slug = draft.Slug; ViewBag.Name = draft.Name; ViewBag.OwnerEmail = draft.OwnerEmail;
            ViewBag.OwnerFullName = draft.OwnerFullName; ViewBag.Kind = ParseKind(draft.Kind);
            if (draft.ExistingEmail != null)
                ViewBag.ExistingAccount = new ExistingOwnerAccountException(draft.ExistingEmail, draft.OtherHotels ?? [], draft.PasswordProvided);
        }
        return View("~/Views/Platform/New.cshtml");
    }

    [HttpPost("Create"), ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(string? slug, string? name, string? ownerEmail, string? ownerPassword,
        string? ownerFullName, bool linkExisting, string? confirmedEmail, string? kind, CancellationToken ct)
    {
        var email = (ownerEmail ?? "").Trim();
        // The confirmation only counts for the e-mail whose hotels the operator was actually shown; if the
        // e-mail was edited after the warning, the new address goes through the check again.
        var confirmed = linkExisting && string.Equals((confirmedEmail ?? "").Trim(), email, StringComparison.OrdinalIgnoreCase);
        try
        {
            // The type has no default: the operator must say whether this is a Demo or a Live hotel.
            var hotelKind = ParseKind(kind) ?? throw new ArgumentException("Otel türünü seçin: Demo ya da Canlı.");
            var result = await onboarding.CreateAsync(slug ?? "", name ?? "", email, ownerPassword ?? "", ownerFullName, confirmed, ct, hotelKind);
            TempData["PlatformMessage"] = result.CreatedNewUser
                ? $"'{result.Tenant.Name}' oteli oluşturuldu ve '{email}' için yeni bir otel sahibi hesabı açıldı. Şimdi otel adresini ekleyip doğrulayın, ardından oteli etkinleştirin."
                : ExistingOwnerLinkedMessage(result.Tenant.Name, email, result.OtherHotels);
            return RedirectToAction(nameof(Detail), null, new { id = result.Tenant.Id }, NewHotelNextSection);
        }
        catch (ExistingOwnerAccountException ex)
        {
            // Nothing was created. Show which hotels the account already belongs to (platform operator only,
            // behind the 2FA-gated [PlatformOwner] filter) and ask for an explicit confirmation.
            return BackToNew(new(slug, name, ownerEmail, ownerFullName, kind, ex.Message, ex.Email, ex.OtherHotels.ToList(), ex.PasswordProvided));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BackToNew(new(slug, name, ownerEmail, ownerFullName, kind, ex.Message));
        }
    }

    private IActionResult BackToNew(NewHotelDraft draft)
    {
        FormDraft.Save(TempData, NewHotelDraftKey, draft, ModelState);
        return Redirect("/Platform/New");
    }

    // ---- Hotel detail ----
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id, CancellationToken ct)
    {
        var model = await BuildDetailAsync(id, ct);
        if (model is null) { TempData["PlatformError"] = "Otel bulunamadı."; return RedirectToAction(nameof(Index)); }
        return View("~/Views/Platform/Detail.cshtml", model);
    }

    // ---- Section saves (each touches only its own fields; on error the view re-renders with the
    //      submitted values preserved and the message shown next to that section) ----
    [HttpPost("{id:guid}/General"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveGeneral(Guid id, string? name, string? timeZoneId, CancellationToken ct)
    {
        try { await catalog.UpdateGeneralAsync(id, name ?? "", timeZoneId ?? "", ct); }
        catch (Exception ex) { return await SectionErrorAsync(id, "general", Message(ex), ct, name: name, timeZoneId: timeZoneId); }
        TempData["PlatformMessage"] = "Genel bilgiler güncellendi.";
        return BackToSection(id, SectionGeneral);
    }

    [HttpPost("{id:guid}/Address"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeAddress(Guid id, string? host, CancellationToken ct)
    {
        try { await catalog.ChangeAddressAsync(id, host ?? "", ct); }
        catch (Exception ex) { return await SectionErrorAsync(id, "address", Message(ex), ct, host: host); }
        TempData["PlatformMessage"] = "Otel adresi ayarlandı. Sahiplik doğrulanana kadar bu adrese trafik yönlenmez.";
        return BackToSection(id, SectionAddress);
    }

    [HttpPost("{id:guid}/Owner"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeOwner(Guid id, string? ownerEmail, CancellationToken ct)
    {
        try { await catalog.ChangeOwnerAsync(id, ownerEmail ?? "", ct); }
        catch (Exception ex) { return await SectionErrorAsync(id, "owner", Message(ex), ct, ownerEmail: ownerEmail); }
        TempData["PlatformMessage"] = "Otel sahibi güncellendi. Eski sahibin bu oteldeki erişimi sonlandırıldı.";
        return BackToSection(id, SectionOwner);
    }

    [HttpPost("{id:guid}/Modules"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetModules(Guid id, string? packageName, string[]? modules, CancellationToken ct)
    {
        try
        {
            _ = await catalog.GetAsync(id, ct) ?? throw new InvalidOperationException("Otel bulunamadı.");
            // Karar kilit içinde güncel duruma göre verilir; bu okuma yalnız varlık kontrolüdür.
            var applied = await channex.ApplyPackageAsync(id, packageName, modules, ct);
            if (applied.Action == ChannexPackageAction.Disabled && !string.IsNullOrWhiteSpace(applied.Status.LastError))
                TempData["PlatformError"] = "Channex yerelde kapatıldı; uzak webhook kapatılamadı: " + applied.Status.LastError;
        }
        catch (Exception ex) { return await SectionErrorAsync(id, "modules", Message(ex), ct, packageName: packageName, modules: modules); }
        TempData["PlatformMessage"] = "Otelin paketi ve modülleri güncellendi.";
        return BackToSection(id, SectionModules);
    }

    [HttpPost("{id:guid}/PaymentProvider"), ValidateAntiForgeryToken]
    // Sanal POS tasarımı §6: POS bilgilerini yalnız platform girer. Otelin tek etkin sağlayıcısı iyzico veya NestPay olur.
    public async Task<IActionResult> SetPaymentProvider(Guid id, string? apiKey, string? secretKey, string? environment, bool enabled, bool confirmLive,
        CancellationToken ct, string? provider = null, string? bank = null, string? storeNo = null, string? storeKey = null,
        string? apiUser = null, string? apiPassword = null)
    {
        var actor = new PaymentCredentialActor(PaymentCredentialAudit.SourcePlatform,
            User.FindFirstValue(ClaimTypes.NameIdentifier), User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "");
        try
        {
            if (IVA.HotelManagement.Core.Constants.PaymentProviders.Normalize(provider) == IVA.HotelManagement.Core.Constants.PaymentProviders.NestPay)
                await paymentCredentials!.SaveNestPayAsync(id, bank, environment, storeNo, storeKey, apiUser, apiPassword, enabled, confirmLive, actor, ct);
            else
                await paymentCredentials!.SaveAsync(id, apiKey, secretKey, environment, enabled, confirmLive, actor, ct, provider);
        }
        catch (Exception ex) { return await SectionErrorAsync(id, "payment", Message(ex), ct); }
        TempData["PlatformMessage"] = "Ödeme sağlayıcısı ayarları kaydedildi.";
        return BackToSection(id, SectionPayment);
    }

    [HttpGet("{id:guid}/PaymentTest")]
    public async Task<IActionResult> PaymentTest(Guid id, [FromServices] IServiceScopeFactory scopes, CancellationToken ct)
    {
        var tenant = await catalog.GetAsync(id, ct);
        var status = tenant == null ? null : await paymentCredentials!.GetStatusAsync(id, ct);
        if (tenant == null || status is not { Configured: true, Environment: "sandbox" }
            || !ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.OnlinePayment)) return NotFound();
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(id, ct);
        var db = scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Data.ApplicationDbContext>();
        var rows = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.Reservations.Where(r => r.GuestName == "IVA POS test" && r.GuestEmail == "pos-test@example.test"
                && (r.Currency == "TL" || r.Currency == "TRY") && r.TotalPrice > r.PaidAmount
                && (r.Status == IVA.HotelManagement.Core.Enums.ReservationStatus.Pending
                    || r.Status == IVA.HotelManagement.Core.Enums.ReservationStatus.Confirmed))
                .OrderByDescending(r => r.Id).Take(10).Select(r => new PlatformPaymentTestReservation(r.Id, r.TotalPrice - r.PaidAmount)), ct);
        return View(new PlatformPaymentTestViewModel(id, tenant.Name, rows));
    }

    [HttpPost("{id:guid}/PaymentTest"), ValidateAntiForgeryToken]
    public async Task<IActionResult> OpenPaymentTest(Guid id, int reservationId, [FromServices] IServiceScopeFactory scopes, CancellationToken ct)
    {
        var tenant = await catalog.GetAsync(id, ct);
        var domain = tenant?.Domains.FirstOrDefault(d => d.VerifiedAt != null);
        var status = tenant == null ? null : await paymentCredentials!.GetStatusAsync(id, ct);
        if (tenant == null || domain == null || status is not { Configured: true, Environment: "sandbox" }
            || !ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.OnlinePayment)) return NotFound();
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(id, ct);
        var db = scope.ServiceProvider.GetRequiredService<IVA.HotelManagement.Infrastructure.Data.ApplicationDbContext>();
        var reservation = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleOrDefaultAsync(
            db.Reservations.Where(r => r.Id == reservationId && r.GuestName == "IVA POS test" && r.GuestEmail == "pos-test@example.test"
                && (r.Currency == "TL" || r.Currency == "TRY") && r.TotalPrice > r.PaidAmount
                && (r.Status == IVA.HotelManagement.Core.Enums.ReservationStatus.Pending
                    || r.Status == IVA.HotelManagement.Core.Enums.ReservationStatus.Confirmed)), ct);
        if (reservation == null) return NotFound();
        GuestReservationAccess.ProtectResponse(Response);
        return Redirect(TenantUrl(domain.Host, $"/Payment/Checkout/{reservation.Id}{GuestAccessTokens.Query(reservation.GuestAccessToken)}"));
    }

    // Actions with no text input: the result goes through TempData (address verification shows it in the address
    // section; activate/suspend change the whole page and use the top banner).
    [HttpPost("{id:guid}/VerifyDomain"), ValidateAntiForgeryToken]
    public Task<IActionResult> VerifyDomain(Guid id, Guid domainId, CancellationToken ct) => RunDetail(id, SectionAddress, async () =>
    {
        await catalog.VerifyDomainAsync(id, domainId, ct);
        return "Adres doğrulandı olarak işaretlendi.";
    });

    [HttpPost("{id:guid}/Active"), ValidateAntiForgeryToken]
    public Task<IActionResult> SetActive(Guid id, bool active, CancellationToken ct) => RunDetail(id, null, async () =>
    {
        await catalog.SetActiveAsync(id, active, ct);
        return active ? "Otel etkinleştirildi." : "Otel askıya alındı.";
    });

    // ---- Hotel type (Demo / Live). Live -> Demo is the gate to deletion, so it needs the typed short name. ----
    [HttpPost("{id:guid}/Kind"), ValidateAntiForgeryToken]
    public async Task<IActionResult> ChangeKind(Guid id, string? kind, bool confirmKind, string? confirmSlug, CancellationToken ct)
    {
        var target = ParseKind(kind);
        try
        {
            if (target is null) throw new ArgumentException("Otel türü Demo ya da Canlı olmalıdır.");
            await catalog.ChangeKindAsync(id, target.Value, confirmKind, confirmSlug, ct);
        }
        catch (Exception ex) { return await SectionErrorAsync(id, "kind", Message(ex), ct); }
        TempData["PlatformMessage"] = target == TenantKind.Demo
            ? "Otel Demo olarak işaretlendi. Askıya alınıp Channex'i kapatıldığında silinebilir."
            : "Otel Canlı olarak işaretlendi. Canlı oteller silinemez.";
        return BackToSection(id, SectionKind);
    }

    // ---- Guest-site demo strip (docs/GUEST_ROOM_CARDS.md §5): only the platform turns it on/off; the hotel panel cannot. ----
    [HttpPost("{id:guid}/DemoNotice"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SetDemoNotice(Guid id, bool enabled, string? textTr, string? textEn, string? textAr, CancellationToken ct)
    {
        try
        {
            _ = await catalog.GetAsync(id, ct) ?? throw new InvalidOperationException("Otel bulunamadı.");
            var actor = User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "";
            await demoNotice!.SaveAsync(id, enabled,
                new Dictionary<string, string?> { ["tr"] = textTr, ["en"] = textEn, ["ar"] = textAr }, actor, ct);
        }
        catch (Exception ex)
        {
            return await SectionErrorAsync(id, "demo", Message(ex), ct, demoInput: new TenantDemoNoticeStatus(enabled,
                new Dictionary<string, string?> { ["tr"] = textTr, ["en"] = textEn, ["ar"] = textAr }));
        }
        TempData["PlatformMessage"] = enabled
            ? "Tanıtım şeridi açık: misafir sitesinin bütün sayfalarında görünür."
            : "Tanıtım şeridi kapatıldı.";
        return BackToSection(id, SectionDemoNotice);
    }

    // ---- Google Vision (pasaport/kimlik okuma, docs/PASSPORT_OCR_VISION.md): anahtarı yalnız platform girer, test eder, kaldırır.
    //      Anahtar yalnız POST gövdesinde gelir; hiçbir yanıtta, adreste ya da günlükte geri verilmez. ----
    [HttpPost("{id:guid}/Vision"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveVisionKey(Guid id, string? apiKey, CancellationToken ct)
    {
        if (vision is null) return NotFound();
        try { await vision.SaveAsync(id, apiKey, ActorEmail(), ct); }
        catch (Exception ex) { return await SectionErrorAsync(id, "vision", Message(ex), ct); }
        TempData["PlatformMessage"] = "Google Vision anahtarı kaydedildi.";
        return BackToSection(id, SectionVision);
    }

    [HttpPost("{id:guid}/Vision/Remove"), ValidateAntiForgeryToken]
    public Task<IActionResult> RemoveVisionKey(Guid id, CancellationToken ct) => RunDetail(id, SectionVision, async () =>
    {
        if (vision is null) throw new InvalidOperationException("Google Vision ayarı kullanılamıyor.");
        return await vision.RemoveAsync(id, ActorEmail(), ct)
            ? "Google Vision anahtarı kaldırıldı."
            : "Kayıtlı Google Vision anahtarı yoktu.";
    });

    // Yazılan anahtar (kaydedilmez) ya da kayıtlı anahtarla en küçük gerçek Vision çağrısı; sonuç kısa bildirimdir (JSON).
    [HttpPost("{id:guid}/Vision/Test"), ValidateAntiForgeryToken]
    public async Task<IActionResult> TestVisionKey(Guid id, string? apiKey, CancellationToken ct)
    {
        if (vision is null) return NotFound();
        try
        {
            var result = await vision.TestAsync(id, apiKey, ActorEmail(), ct);
            return Json(new { ok = result.Ok, message = result.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Json(new { ok = false, message = ex.Message });
        }
    }

    // ---- Döviz kurları (ExchangeRate-API, docs/EXCHANGE_RATES_PLATFORM.md): otel bazlı anahtarı yalnız platform girer, test eder,
    //      kaldırır (Google Vision kartıyla aynı kalıp). Anahtar yalnız POST gövdesinde gelir; hiçbir yanıtta, adreste ya da günlükte
    //      geri verilmez. Kaydet o otelin kurlarını hemen bir kez yeniler. ----
    [HttpPost("{id:guid}/ExchangeRate"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveExchangeRateKey(Guid id, string? apiKey, CancellationToken ct)
    {
        if (exchangeRates is null) return NotFound();
        string message;
        try { message = await exchangeRates.SaveAsync(id, apiKey, ActorEmail(), ct); }
        catch (Exception ex) { return await SectionErrorAsync(id, "exchangeRate", Message(ex), ct); }
        TempData["PlatformMessage"] = message;
        return BackToSection(id, SectionExchangeRate);
    }

    [HttpPost("{id:guid}/ExchangeRate/Remove"), ValidateAntiForgeryToken]
    public Task<IActionResult> RemoveExchangeRateKey(Guid id, CancellationToken ct) => RunDetail(id, SectionExchangeRate, async () =>
    {
        if (exchangeRates is null) throw new InvalidOperationException("Döviz kuru ayarı kullanılamıyor.");
        return await exchangeRates.RemoveAsync(id, ActorEmail(), ct)
            ? "Döviz kuru API anahtarı kaldırıldı. Otel son kaydedilen kurlarla devam eder."
            : "Kayıtlı döviz kuru API anahtarı yoktu.";
    });

    // Yazılan anahtar (kaydedilmez) ya da kayıtlı anahtarla tek sağlayıcı çağrısı; sonuç kısa bildirimdir (JSON).
    [HttpPost("{id:guid}/ExchangeRate/Test"), ValidateAntiForgeryToken]
    public async Task<IActionResult> TestExchangeRateKey(Guid id, string? apiKey, CancellationToken ct)
    {
        if (exchangeRates is null) return NotFound();
        try
        {
            var result = await exchangeRates.TestAsync(id, apiKey, ActorEmail(), ct);
            return Json(new { ok = result.Ok, message = result.Message });
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return Json(new { ok = false, message = ex.Message });
        }
    }

    private string ActorEmail() => User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? "";

    // ---- Demo hotel deletion: separate confirmation screen, every precondition re-checked on POST ----
    [HttpGet("{id:guid}/Delete")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var preview = deletion is null ? null : await deletion.PreviewAsync(id, ct);
        if (preview is null) { TempData["PlatformError"] = "Otel bulunamadı."; return RedirectToAction(nameof(Index)); }
        // A Live hotel has no delete screen at all.
        if (preview.Kind != TenantKind.Demo)
        {
            TempData["PlatformError"] = "Canlı oteller silinemez.";
            return RedirectToAction(nameof(Detail), new { id });
        }
        return View("~/Views/Platform/Delete.cshtml", preview);
    }

    [HttpPost("{id:guid}/Delete"), ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteConfirmed(Guid id, string? confirmSlug, bool confirmDelete, CancellationToken ct)
    {
        if (deletion is null) return NotFound();
        try
        {
            var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
            var actorName = User.FindFirstValue(ClaimTypes.Email) ?? User.Identity?.Name ?? actorId;
            var result = await deletion.DeleteAsync(id, confirmSlug, confirmDelete, actorId, actorName, ct);
            var accounts = result.AccountsKept > 0
                ? $" {result.AccountsDeleted} hesap silindi, başka otelde de kullanılan {result.AccountsKept} hesap korundu (yalnız bu oteldeki üyelikleri kaldırıldı)."
                : $" {result.AccountsDeleted} hesap silindi.";
            TempData["PlatformMessage"] = $"'{result.Name}' (/{result.Slug}) Demo oteli silindi: {result.Rows} kayıt, {result.FileCount} dosya." + accounts
                + (result.FilesDeleted ? "" : " Diskteki dosyalar silinemedi; sunucu günlüğüne bakın.");
            return RedirectToAction(nameof(Index));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or ChannexStagingException)
        {
            var preview = await deletion.PreviewAsync(id, ct);
            if (preview is null) { TempData["PlatformError"] = "Otel bulunamadı."; return RedirectToAction(nameof(Index)); }
            if (preview.Kind != TenantKind.Demo)
            {
                TempData["PlatformError"] = "Canlı oteller silinemez.";
                return RedirectToAction(nameof(Detail), new { id });
            }
            ViewBag.Error = ex.Message;
            return View("~/Views/Platform/Delete.cshtml", preview);
        }
    }

    public static TenantKind? ParseKind(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "demo" => TenantKind.Demo,
        "live" => TenantKind.Live,
        _ => null
    };

    public static string KindText(TenantKind kind) => kind == TenantKind.Demo ? "Demo" : "Canlı";

    [HttpPost("{id:guid}/Channex/Disable"), ValidateAntiForgeryToken]
    public Task<IActionResult> DisableChannex([FromRoute] Guid id, CancellationToken ct) => RunChannex(id, () => channex.DisableAsync(id, ct));

    // The remote webhook was deleted by hand in the Channex panel; only the local record is cleared, Channex is not called.
    [HttpPost("{id:guid}/Channex/RemoteDeleted"), ValidateAntiForgeryToken]
    public Task<IActionResult> ChannexRemoteDeleted([FromRoute] Guid id, bool confirmRemoteDeleted, CancellationToken ct) =>
        RunDetail(id, SectionChannex, async () =>
        {
            await channex.ForgetRemoteWebhookAsync(id, confirmRemoteDeleted, User.FindFirstValue(ClaimTypes.NameIdentifier), ct);
            return "Uzak Channex webhook kaydı elle silinmiş olarak işaretlendi; Channex'e istek atılmadı.";
        });

    // ---- Channex setup: the connection lives here; room mapping and the source choice stay in the hotel panel ----
    [HttpGet("{id:guid}/Channex")]
    public async Task<IActionResult> ChannexSetup([FromRoute] Guid id, CancellationToken ct)
    {
        var tenant = await catalog.GetAsync(id, ct);
        if (tenant is null) { TempData["PlatformError"] = "Otel bulunamadı."; return RedirectToAction(nameof(Index)); }
        var domain = tenant.Domains.FirstOrDefault();
        var operations = channelSupport == null ? new ChannexOperationsViewModel() : await channelSupport.ReadAsync(id, ct, User.FindFirstValue(ClaimTypes.NameIdentifier));
        operations.Message = TempData["ChannexMessage"] as string;
        operations.Warning = TempData["ChannexWarning"] as string;
        operations.Error ??= TempData["ChannexError"] as string;
        return View("~/Views/Platform/ChannexSetup.cshtml", new PlatformChannexSetupViewModel
        {
            Id = tenant.Id, Name = tenant.Name, Operations = operations,
            Status = await channex.GetStatusAsync(id, ct),
            Connection = await channex.GetConnectionAsync(id, ct),
            SourcePanelUrl = domain != null ? TenantUrl(domain.Host, "/Admin/ChannelSource") : null,
            MappingPanelUrl = domain != null ? TenantUrl(domain.Host, "/admin/ChannelManager") : null
        });
    }

    [HttpPost("{id:guid}/Channex/Connection"), ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveChannexConnection([FromRoute] Guid id, ChannexConnectViewModel model, CancellationToken ct)
    {
        var result = InvalidEnvironment() ? new ChannexConnectionResult(null, EnvironmentError)
            : await channex.SaveConnectionAsync(id, model, ct);
        if (result.Error != null) TempData["PlatformError"] = result.Error;
        else TempData["PlatformMessage"] = result.Message;
        return RedirectToAction(nameof(ChannexSetup), new { id });
    }

    [HttpPost("{id:guid}/Channex/Test"), ValidateAntiForgeryToken]
    public async Task<IActionResult> TestChannexConnection([FromRoute] Guid id, ChannexConnectViewModel model, CancellationToken ct)
    {
        var result = InvalidEnvironment() ? new ChannexConnectionTest(null, EnvironmentError, [])
            : await channex.TestConnectionAsync(id, model, ct);
        return Json(new { message = result.Message, error = result.Error,
            properties = result.Properties.Select(p => new { id = p.Id, title = p.Title }) });
    }

    private const string EnvironmentError = "Channex ortamı yalnız Staging veya Production olabilir.";

    // An unknown value must not fall back to the default environment.
    private bool InvalidEnvironment() =>
        ModelState.TryGetValue(nameof(ChannexConnectViewModel.Environment), out var entry) && entry.Errors.Count > 0;

    private async Task<IActionResult> RunChannex(Guid id, Func<Task<ChannexActivationStatus>> action)
    {
        try
        {
            var status = await action();
            switch (status.State)
            {
                case ChannexActivationState.Active:
                    TempData["PlatformMessage"] = "Channex Kanal Yöneticisi etkinleştirildi ve uzak webhook doğrulandı."; break;
                case ChannexActivationState.SetupPending:
                    TempData["PlatformMessage"] = "Channex Kanal Yöneticisi açık; kurulum bekleniyor: " + string.Join(" ", status.Missing); break;
                case ChannexActivationState.ConnectionError:
                    TempData["PlatformError"] = status.LastError ?? "Channex bağlantı hatası. Yeniden deneyin."; break;
                default: // Off
                    TempData["PlatformMessage"] = string.IsNullOrWhiteSpace(status.LastError)
                        ? "Channex Kanal Yöneticisi kapatıldı."
                        : "Channex yerelde kapatıldı; uzak webhook kapatılamadı: " + status.LastError;
                    break;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ChannexStagingException) { TempData["PlatformError"] = ex.Message; }
        catch (Exception) { TempData["PlatformError"] = "İşlem tamamlanamadı. Bilgileri kontrol edip tekrar deneyin."; }
        return BackToSection(id, SectionChannex);
    }

    // section == null: page-wide change (activate/suspend); back to the top of Detail. The result is a toast either way.
    private async Task<IActionResult> RunDetail(Guid id, string? section, Func<Task<string>> action)
    {
        try { TempData["PlatformMessage"] = await action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { TempData["PlatformError"] = ex.Message; }
        catch (Exception) { TempData["PlatformError"] = "İşlem tamamlanamadı. Bilgileri kontrol edip tekrar deneyin."; }
        return section == null ? RedirectToAction(nameof(Detail), new { id }) : BackToSection(id, section);
    }

    // Detail section ids (also the URL fragments). A section save returns to its own section (#fragment, so the
    // page without JavaScript lands there too). The result message itself is only a toast (Views/Shared/_Toasts.cshtml).
    public const string SectionGeneral = "genel", SectionAddress = "adres", SectionOwner = "sahip", SectionModules = "moduller",
        SectionPayment = "odeme", SectionChannex = "channex", SectionKind = "tur", SectionDemoNotice = "tanitim", SectionVision = "vision",
        SectionExchangeRate = "doviz";

    private RedirectToActionResult BackToSection(Guid id, string section) =>
        RedirectToAction(nameof(Detail), null, new { id }, section);

    private static string Message(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or ChannexStagingException ? ex.Message : "İşlem tamamlanamadı. Bilgileri kontrol edip tekrar deneyin.";

    private async Task<IActionResult> SectionErrorAsync(Guid id, string section, string message, CancellationToken ct,
        string? name = null, string? timeZoneId = null, string? host = null, string? ownerEmail = null,
        string? packageName = null, string[]? modules = null, TenantDemoNoticeStatus? demoInput = null)
    {
        var model = await BuildDetailAsync(id, ct);
        if (model is null) { TempData["PlatformError"] = "Otel bulunamadı."; return RedirectToAction(nameof(Index)); }
        model.ErrorSection = section;
        model.ErrorMessage = message;
        // Preserve exactly what the user submitted in the failed section.
        if (section == "general") { model.Name = name ?? model.Name; if (!string.IsNullOrWhiteSpace(timeZoneId)) model.TimeZoneId = timeZoneId!; }
        else if (section == "address") model.AddressInput = host; // keep the saved address/verification/links intact
        else if (section == "owner") model.OwnerEmailInput = ownerEmail;
        else if (section == "modules") { model.PackageName = packageName; model.SelectedModulesInput = (modules ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase); }
        else if (section == "demo" && demoInput != null) model.DemoNotice = demoInput;
        return View("~/Views/Platform/Detail.cshtml", model);
    }

    private async Task<PlatformDetailViewModel?> BuildDetailAsync(Guid id, CancellationToken ct)
    {
        var tenant = await catalog.GetAsync(id, ct);
        if (tenant is null) return null;
        var domain = tenant.Domains.FirstOrDefault();
        var owner = tenant.Memberships.FirstOrDefault(m => m.Role == TenantRole.Owner);
        var status = await channex.GetStatusAsync(id, ct);
        var outage = tenant.IsActive && status.State == ChannexActivationState.Active
            ? (await channex.GetOutagesAsync([id], ct)).GetValueOrDefault(id) : null;
        return new PlatformDetailViewModel
        {
            Id = tenant.Id, Name = tenant.Name, Slug = tenant.Slug, IsActive = tenant.IsActive, TimeZoneId = tenant.TimeZoneId,
            HotelKind = tenant.Kind,
            HasAddress = domain != null, DomainId = domain?.Id, Address = domain?.Host, AddressVerified = domain?.VerifiedAt != null,
            OwnerEmail = owner?.User?.Email ?? owner?.User?.UserName, OwnerName = owner?.User?.FullName, OwnerActive = owner?.IsActive ?? false,
            PackageName = tenant.PackageName, AllowedModulesJson = tenant.AllowedModulesJson,
            HotelUrl = domain != null ? TenantUrl(domain.Host, "/") : null,
            PanelUrl = domain != null ? TenantUrl(domain.Host, "/Admin/Dashboard") : null,
            ChannelProblem = channelSupport != null && (await channelSupport.ProblemsAsync([id], ct)).Contains(id),
            ChannexActive = status.State == ChannexActivationState.Active,
            ChannexSetupPending = status.State == ChannexActivationState.SetupPending,
            ChannexConnectionError = status.State == ChannexActivationState.ConnectionError,
            ChannexRemotePresent = status.RemoteRecordPresent,
            ChannexCallbackUrl = status.CallbackUrl,
            ChannexLastError = status.LastError,
            ChannexOutage = outage,
            ChannexMissing = status.Missing.ToList(),
            PaymentProvider = paymentCredentials == null ? null : await paymentCredentials.GetStatusAsync(id, ct),
            DemoNotice = demoNotice == null ? null : await demoNotice.GetAsync(id, ct),
            Vision = vision == null ? null : await vision.GetStatusAsync(id, ct),
            ExchangeRate = exchangeRates == null ? null : await exchangeRates.GetStatusAsync(id, ct),
        };
    }

    public static string RoleText(TenantRole role) => role switch
    {
        TenantRole.Owner => "Sahip",
        TenantRole.Administrator => "Yönetici",
        TenantRole.Agency => "Acente",
        _ => "Personel"
    };

    public static string HotelListText(IEnumerable<TenantOnboardingService.LinkedHotel> hotels) =>
        string.Join(", ", hotels.Select(h => $"{h.Name} ({RoleText(h.Role)}{(h.IsActive ? "" : ", pasif")})"));

    public static string ExistingOwnerLinkedMessage(string hotelName, string email,
        IReadOnlyList<TenantOnboardingService.LinkedHotel> otherHotels)
    {
        var message = $"'{hotelName}' oteli oluşturuldu ve mevcut '{email}' hesabı otel sahibi olarak bağlandı. " +
                      "Bu hesabın mevcut şifresi geçerli; şifre ve ad değiştirilmedi.";
        if (otherHotels.Count > 0)
            message += $" Bu hesap başka otellerde de yetkili: {HotelListText(otherHotels)}.";
        return message + " Şimdi otel adresini ekleyip doğrulayın, ardından oteli etkinleştirin.";
    }

    // Absolute URL to a hotel host that also works on the local pilot (keeps the current port).
    private string TenantUrl(string host, string path)
    {
        var port = Request.Host.Port;
        var authority = port == null ? host : $"{host}:{port.Value}";
        return $"{Request.Scheme}://{authority}{path}";
    }
}
