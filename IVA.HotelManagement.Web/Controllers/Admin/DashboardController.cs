using IVA.HotelManagement.Core.Enums;
using Microsoft.Extensions.DependencyInjection;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager,Staff")]
[StaffLeastPrivilege]
[Route("Admin/[controller]")]
public class DashboardController : Controller
{
    private readonly IDashboardService _dashboardService;
    private readonly IPermissionService _permissionService;

    public DashboardController(IDashboardService dashboardService, IPermissionService permissionService)
    {
        _dashboardService = dashboardService;
        _permissionService = permissionService;
    }

    [HttpGet]
    [Route("")]
    [Route("Index")]
    [StaffAllowed]
    public async Task<IActionResult> Index()
    {
        if (User.IsInRole("Manager"))
        {
            var hasDashboard = await _permissionService.HasPermissionAsync("Manager", "dashboard.view");
            if (!hasDashboard)
                return RedirectToAction("Index", "Calendar");

            ViewBag.ShowFinance = await _permissionService.HasPermissionAsync("Manager", "dashboard.finance");
            ViewBag.ShowCalendar = await _permissionService.HasPermissionAsync("Manager", "calendar.view");
            ViewBag.ShowReports = await _permissionService.HasPermissionAsync("Manager", "reports.view");
            ViewBag.ShowReservations = await _permissionService.HasPermissionAsync("Manager", "reservations.view");
        }
        else
        {
            ViewBag.ShowFinance = User.IsInRole("Admin");
            ViewBag.ShowCalendar = true;
            ViewBag.ShowReports = User.IsInRole("Admin");
            ViewBag.ShowReservations = true;
        }

        // 16.11.2026 günlük durum kartı: takvimdeki "Günlük Konaklama Durumu" bölümünden taşınan hızlı işlemler aynı izinle
        // görünür. Giriş/çıkış /Admin/Calendar/UpdateDailyStatus'a gider (calendar.view; Staff da sahip), WhatsApp aynı
        // listede görünüyordu; "Tahsilat al" takvimde olduğu gibi ön büroya gösterilmez.
        ViewBag.CanDailyStatus = (bool)ViewBag.ShowCalendar;
        ViewBag.CanDailyCollect = (bool)ViewBag.ShowCalendar && await CanAsync("reservations.edit");

        // Heritage T3c: "Geldi mi?" kartındaki Giriş yaptı / Konakladı. Ön büro da onaylı kayıtta giriş/çıkış yapabilir
        // (ReservationStatusTransitions); sunucu UpdateStatus'ta yine denetler.
        ViewBag.CanAnswerArrival = User.IsInRole("Admin") || StaffAccess.IsStaffOnly(User)
            || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", "reservations.edit"));
        ViewBag.CanMarkNoShow = await CanAsync("reservations.edit");
        // Heritage T3c-2: onay bekleyen satıra tıklanınca önizleme (+ onayla). Ön büro önizleme/onay görmez (detaya gider).
        ViewBag.CanPreview = await CanAsync("reservations.view");
        ViewBag.CanApprove = await CanAsync("reservations.edit");
        // Karar bekleyen kart ödemeleri uyarısı: rezervasyonu görebilen yönetici/müdür; ön büro görmez.
        ViewBag.ShowPaymentAttention = await CanAsync("reservations.view");
        // Heritage T3e: aktif bir dilde misafire görünen metin (oda, oda tipi, yasal, iptal, fiyat planı) eksikse kart.
        // SaaS farkı: Heritage languages.view ister; hedefte dil yönetimi platformda, kart otelin düzeltebileceği metinleri
        // gösterdiği için oda çevirisi iznine bağlı.
        if (await CanAsync("roomtranslations.view")
            && HttpContext?.RequestServices?.GetService<ITranslationCoverageService>() is { } coverage)
            ViewBag.LanguageGaps = (await coverage.GetCoverageAsync())
                .Where(c => !c.IsDefault && c.GateMissing.Count > 0)
                .ToList();

        // Misafirin seçebileceği ödeme yöntemi yoksa site rezervasyon alamaz; sahibi bunu ilk ekranda görsün.
        if (await CanAsync("reservations.edit")
            && HttpContext?.RequestServices?.GetService<ISiteSettingService>() is { } siteSettings
            && PaymentMethods.OfflineOffered(await siteSettings.GetAllAsync()).Count == 0)
        {
            var online = HttpContext.RequestServices.GetService<IOnlinePaymentAvailability>();
            ViewBag.NoGuestPaymentMethod = online == null || !await online.IsAvailableAsync();
        }

        ViewData["ActiveMenu"] = "Dashboard";
        // Yalnızca bugün (yıllık/aylık görünüm Raporlar sayfasında; 16.11.2026'dan beri Bugün'de Raporlar sekmesi yok).
        var data = await _dashboardService.GetDashboardDataAsync();
        return View("~/Views/Admin/Dashboard/Index.cshtml", data);
    }

    // Admin her şeye; Manager rol izniyle. Staff (ön büro) burada hiçbir izni karşılamaz.
    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin")
        || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", permission));

    // ===== REZERVASYON ÖNİZLEME (Heritage T3c-2) =====
    // Bugün ekranında onay bekleyen satıra tıklanınca açılan küçük pencere (mobilde alttan açılan panel).
    // Grup üyeliği sunucuda çözülür; onayda önizleme sürümü oda kilitleri altında tekrar doğrulanır.
    [HttpGet("Preview/{id:int}")]
    [RequirePermission("reservations.view")]
    public async Task<IActionResult> Preview(int id)
    {
        var approvals = HttpContext?.RequestServices?.GetService<IDashboardApprovalService>();
        if (approvals == null) return NotFound();
        var reservation = await approvals.PreviewAsync(id);
        if (reservation == null) return NotFound();

        ViewBag.ShowFinance = await CanAsync("dashboard.finance");
        ViewBag.CanApprove = await CanAsync("reservations.edit");
        ViewBag.ApprovalVersion = reservation.Version;
        // Informational badges stay in the authorized panel; do not add profile data to the guest confirmation DTO.
        ViewBag.GuestBadges = HttpContext?.RequestServices?.GetService<IGuestProfileService>() is { } guests
            ? await guests.BadgesAsync(reservation.Rooms.Select(r => r.ReservationId))
            : new Dictionary<int, IVA.HotelManagement.Core.DTOs.GuestBadge>();
        return reservation.IsGroup
            ? PartialView("~/Views/Admin/Dashboard/_GroupReservationPreview.cshtml", reservation)
            : PartialView("~/Views/Admin/Dashboard/_ReservationPreview.cshtml", reservation.Rooms.Single());
    }

    [HttpPost("Approve")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string version)
    {
        if (!await CanAsync("reservations.view")) return Forbid();
        if (string.IsNullOrWhiteSpace(version)) return BadRequest();
        var approvals = HttpContext?.RequestServices?.GetService<IDashboardApprovalService>();
        if (approvals == null) return NotFound();
        var (success, error) = await approvals.ApproveAsync(id, version);
        return Json(new { success, message = error });
    }
}
