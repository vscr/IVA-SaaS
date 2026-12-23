using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Controllers.Admin;

/// <summary>
/// Acente A-a (16.11.2026, Acente-Sayfalari-Tasarim §2): tek "Acenteler" sayfası. Onay bekleyen acente talepleri, acente
/// listesi ve adresle açılan çekmece (Bilgiler / Fiyatlar / Kullanıcılar / Rezervasyonlar / Ekstre).
/// Yetki: <c>reservations.edit</c> olan (Admin, izinli Manager) onay bölümünü ve listeyi görür, talebi onaylar/reddeder;
/// acente ekleme, düzenleme, kullanıcı ve fiyat işleri yalnız Admin. Personel (Staff) giremez; modül kapalıysa 404.
/// POST adresleri eskisiyle aynıdır. Kısmi kayıt (partial-submit.js, X-Partial-Submit) sayfanın değişen bölümlerini
/// (_AgencyWorkspace) döner, sayfa yenilenmez; JS kapalı form gönderimi yeni adrese yönlenir.
/// </summary>
[Authorize(Roles = "Admin,Manager")]
[RequireModule(ModuleKeys.Agency)]
[RequirePermission("reservations.edit")]
[Route("Admin/[controller]")]
public class AgencyController : Controller
{
    private const string ManageRoles = "Admin";
    public const string RejectChanged = "Talep bu sayfa açıldıktan sonra değişti veya zaten işlendi; reddedilmedi. Güncel bilgileri kontrol edip yeniden deneyin.";

    private readonly IAgencyService _agencyService;
    private readonly ApplicationDbContext _context;
    private readonly IDashboardApprovalService _approvals;
    private readonly IReservationService _reservations;
    private readonly IReservationNotificationService? _notifications;
    private readonly ITenantContext? _tenant;

    public AgencyController(
        IAgencyService agencyService,
        ApplicationDbContext context,
        IDashboardApprovalService approvals,
        IReservationService reservations,
        IReservationNotificationService? notifications = null,
        ITenantContext? tenant = null)
    {
        _agencyService = agencyService;
        _context = context;
        _approvals = approvals;
        _reservations = reservations;
        _notifications = notifications;
        _tenant = tenant;
    }

    private bool CanManage => User.IsInRole(ManageRoles);
    private bool IsPartial => Request.Headers.ContainsKey(AjaxRequest.PartialSubmitHeader);

    // ===== Sayfa =====

    [HttpGet("")]
    public async Task<IActionResult> Index(int? id, string? tab, [FromQuery(Name = "new")] int? isNew, int? highlight,
        string? liste, DateTime? from, DateTime? to, string? q, string? durum)
    {
        AgencyDrawerModel? drawer = null;
        if (id is { } agencyId)
        {
            drawer = await DrawerAsync(agencyId, AgencyPageModel.NormalizeTab(tab, CanManage), liste, from, to);
            if (drawer == null) return NotFound(); // başka otelin ya da silinmiş acentesi
        }
        else if (isNew == 1 && CanManage)
            drawer = new AgencyDrawerModel { IsNew = true };

        var model = await PageAsync(drawer);
        model.Highlight = highlight;
        model.Query = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        model.Status = durum is "aktif" or "pasif" ? durum : "tumu";
        return View("~/Views/Admin/Agency/Index.cshtml", model);
    }

    // Eski adresler (yer imleri, eski e-postalar) yeni sayfaya açılır (tasarım §2.3).
    [HttpGet("Create")]
    [Authorize(Roles = ManageRoles)]
    public IActionResult Create() => Redirect(AgencyPageModel.Url(isNew: true));

    [HttpGet("Edit/{id}")]
    public IActionResult Edit(int id) => Redirect(AgencyPageModel.Url(id));

    // ===== Onay bölümü (reservations.edit) =====

    // Bugün ekranının sürüm kontrollü servisi: sayfa açıldıktan sonra değişen talep onaylanmaz; grup tek seferde onaylanır.
    [HttpPost("Approve")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Approve(int id, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return BadRequest();
        if (!await _context.Reservations.AsNoTracking().AnyAsync(r => r.Id == id)) return NotFound();
        var (success, error) = await _approvals.ApproveAgencyRequestAsync(id, version);
        return await RequestDoneAsync(success, success ? "Acente talebi onaylandı." : error, id);
    }

    // Red: talep iptal edilir (onay penceresi görünümde, data-confirm). Sürüm aynı kuralla denetlenir.
    [HttpPost("Reject")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(int id, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return BadRequest();
        var row = await _context.Reservations.AsNoTracking().Where(r => r.Id == id)
            .Select(r => new { r.AgencyId, r.Status }).SingleOrDefaultAsync();
        if (row == null) return NotFound();
        if (row.AgencyId == null) return await RequestDoneAsync(false, "Bu rezervasyon bir acente talebi değil.", id);
        var current = (await _approvals.VersionsAsync([id])).GetValueOrDefault(id);
        if (row.Status != ReservationStatus.Pending || current != version)
            return await RequestDoneAsync(false, RejectChanged, id);
        var (success, error) = await _reservations.UpdateStatusAsync(id, ReservationStatus.Cancelled,
            expectedCurrent: ReservationStatus.Pending);
        if (success)
            await ReservationStatusNotify.AfterStatusChangeAsync(_notifications, id, nameof(ReservationStatus.Pending), ReservationStatus.Cancelled);
        return await RequestDoneAsync(success, success ? "Acente talebi reddedildi; rezervasyon iptal edildi." : error, id);
    }

    private async Task<IActionResult> RequestDoneAsync(bool success, string? message, int id)
    {
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = message;
        if (!IsPartial) return Redirect(success ? AgencyPageModel.Path : AgencyPageModel.Path + "?highlight=" + id);
        var model = await PageAsync(null);
        if (!success) model.Highlight = id;
        return Workspace(model);
    }

    // ===== Acente işleri (yalnız Admin) =====

    [HttpPost("Create")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(AgencyCreateDto dto, string? userName, string? userPhone, string? userPassword)
    {
        // Tek adım: ad + ilk kullanıcı. Kullanıcı alanlarının hepsi boşsa yalnız acente oluşturulur (eski form/API).
        var withUser = !string.IsNullOrWhiteSpace(userName) || !string.IsNullOrWhiteSpace(userPhone) || !string.IsNullOrEmpty(userPassword);
        if (withUser)
        {
            if (string.IsNullOrWhiteSpace(userName)) ModelState.AddModelError(nameof(userName), "Kullanıcı adı zorunludur.");
            if (string.IsNullOrWhiteSpace(userPhone)) ModelState.AddModelError(nameof(userPhone), "Telefon zorunludur.");
            if (!AgencyPasswordRules.Valid(userPassword)) ModelState.AddModelError(nameof(userPassword), AgencyPasswordRules.Help);
        }
        string? error = null;
        int? createdId = null;
        if (ModelState.IsValid)
        {
            var user = withUser ? new AgencyUserCreateDto { Name = userName!, Phone = userPhone!, Password = userPassword!, IsActive = true } : null;
            (var success, error, createdId) = await _agencyService.CreateAsync(dto, user);
            if (success)
            {
                TempData["SuccessMessage"] = $"'{dto.Name.Trim()}' acentesi oluşturuldu. Şimdi acente fiyatlarını girebilirsiniz.";
                return await DoneAsync(createdId!.Value, "fiyat");
            }
        }

        // Hata: çekmece gönderilen değerlerle yeniden çizilir (şifre geri yazılmaz), hata alanın altında ve bildirimde.
        if (error != null) ModelState.AddModelError(error.StartsWith("Bu telefon", StringComparison.Ordinal) ? nameof(userPhone) : string.Empty, error);
        ToastMessages.Add(ViewData, ToastMessages.Error, error ?? "Acente oluşturulamadı; işaretli alanları kontrol edin.");
        var drawer = new AgencyDrawerModel { IsNew = true, Form = dto, UserName = userName, UserPhone = userPhone };
        return await RenderAsync(drawer);
    }

    [HttpPost("Edit/{id}")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, AgencyCreateDto dto)
    {
        var before = await _agencyService.GetByIdAsync(id);
        if (before == null) return NotFound();
        if (ModelState.IsValid)
        {
            var (success, error) = await _agencyService.UpdateAsync(id, dto);
            if (success)
            {
                TempData["SuccessMessage"] = (before.IsActive, dto.IsActive) switch
                {
                    (true, false) => "Acente pasife alındı; kullanıcılarının açık oturumları kapatıldı.",
                    (false, true) => "Acente aktif edildi.",
                    _ => "Acente bilgileri kaydedildi."
                };
                return await DoneAsync(id, "bilgi");
            }
            ModelState.AddModelError(string.Empty, error ?? "Acente kaydedilemedi.");
        }
        ToastMessages.Add(ViewData, ToastMessages.Error, "Acente bilgileri kaydedilmedi; işaretli alanları kontrol edin.");
        var drawer = await DrawerAsync(id, "bilgi", null, null, null);
        if (drawer == null) return NotFound();
        drawer.Form = dto;
        return await RenderAsync(drawer);
    }

    [HttpPost("Delete/{id}")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var agency = await _agencyService.GetByIdAsync(id);
        if (agency == null) return NotFound();
        var (success, error) = await _agencyService.DeleteAsync(id);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? $"'{agency.Name}' acentesi silindi." : error;
        return success ? await DoneAsync(null, null) : await DoneAsync(id, "bilgi");
    }

    [HttpPost("AddUser")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddUser(int agencyId, AgencyUserCreateDto dto)
    {
        if (!await AgencyExistsAsync(agencyId)) return NotFound();
        var (success, error) = await _agencyService.AddUserAsync(agencyId, dto);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? $"'{dto.Name.Trim()}' kullanıcısı eklendi." : error;
        return await DoneAsync(agencyId, "kullanici");
    }

    [HttpPost("RemoveUser")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveUser(int userId, int agencyId)
    {
        if (!await UserBelongsAsync(agencyId, userId)) return NotFound();
        var (success, error) = await _agencyService.RemoveUserAsync(userId);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? "Acente kullanıcısı kaldırıldı; açık oturumu kapandı." : error;
        return await DoneAsync(agencyId, "kullanici");
    }

    [HttpPost("SetPassword")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetPassword(int agencyId, int userId, string password)
    {
        if (!await UserBelongsAsync(agencyId, userId)) return NotFound();
        var (success, error) = await _agencyService.SetPasswordAsync(agencyId, userId, password);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success
            ? "Şifre kaydedildi; kullanıcının açık oturumları kapatıldı." : error;
        return await DoneAsync(agencyId, "kullanici");
    }

    [HttpPost("RevokeSessions")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RevokeSessions(int agencyId, int userId)
    {
        if (!await UserBelongsAsync(agencyId, userId)) return NotFound();
        var success = await _agencyService.RevokeSessionsAsync(agencyId, userId);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? "Kullanıcının açık oturumları kapatıldı." : "Kullanıcı bulunamadı.";
        return await DoneAsync(agencyId, "kullanici");
    }

    [HttpPost("SetRoomPrice")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRoomPrice(int agencyId, int roomId, decimal price)
    {
        // Acente A-0: yalnız acente fiyatı yazılır. Odanın genel kahvaltı fiyatı burada değişmez (misafir sitesini de
        // etkiliyordu); kahvaltı fiyatı yalnız oda ekranında düzenlenir. Eski formdan gelen "breakfastPrice" yok sayılır.
        if (!await AgencyExistsAsync(agencyId) || !await _context.Rooms.AsNoTracking().AnyAsync(r => r.Id == roomId)) return NotFound();
        var (success, error) = ModelState.IsValid
            ? await _agencyService.SetRoomPriceAsync(agencyId, roomId, price)
            : (false, "Geçerli bir fiyat girin.");
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? "Acente oda fiyatı kaydedildi." : error;
        return await DoneAsync(agencyId, "fiyat");
    }

    [HttpPost("RemoveRoomPrice")]
    [Authorize(Roles = ManageRoles)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveRoomPrice(int agencyId, int roomId)
    {
        if (!await AgencyExistsAsync(agencyId)) return NotFound();
        var (success, error) = await _agencyService.RemoveRoomPriceAsync(agencyId, roomId);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success
            ? "Acente oda fiyatı kaldırıldı; odanın liste fiyatı geçerli." : error;
        return await DoneAsync(agencyId, "fiyat");
    }

    // ===== Yardımcılar =====

    private Task<bool> AgencyExistsAsync(int agencyId) => _context.Agencies.AsNoTracking().AnyAsync(a => a.Id == agencyId);

    private Task<bool> UserBelongsAsync(int agencyId, int userId) =>
        _context.AgencyUsers.AsNoTracking().AnyAsync(u => u.Id == userId && u.AgencyId == agencyId);

    // Kayıt sonrası: kısmi gönderimde sayfanın değişen bölümleri, JS kapalıyken çekmecenin adresi.
    private async Task<IActionResult> DoneAsync(int? agencyId, string? tab)
    {
        if (!IsPartial) return Redirect(AgencyPageModel.Url(agencyId, tab));
        AgencyDrawerModel? drawer = null;
        if (agencyId is { } id) drawer = await DrawerAsync(id, tab ?? "bilgi", null, null, null);
        return Workspace(await PageAsync(drawer));
    }

    // Doğrulama hatası: tam sayfa (200) ya da kısmi yanıt; çekmece açık kalır.
    private async Task<IActionResult> RenderAsync(AgencyDrawerModel drawer)
    {
        var model = await PageAsync(drawer);
        if (IsPartial) return Workspace(model);
        return View("~/Views/Admin/Agency/Index.cshtml", model);
    }

    private PartialViewResult Workspace(AgencyPageModel model)
    {
        model.IsPartialResult = true;
        return PartialView("~/Views/Admin/Agency/_AgencyWorkspace.cshtml", model);
    }

    private TimeZoneInfo Zone => TenantTimeZone.Resolve(_tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : null);

    private async Task<AgencyPageModel> PageAsync(AgencyDrawerModel? drawer)
    {
        ViewData["ActiveMenu"] = "Agencies";
        var zone = Zone;
        var now = DateTime.UtcNow;
        var requests = await _agencyService.GetPendingRequestsAsync();
        return new AgencyPageModel
        {
            CanManage = CanManage,
            Zone = zone,
            NowUtc = now,
            Today = TimeZoneInfo.ConvertTimeFromUtc(now, zone).Date,
            Requests = requests,
            Versions = await _approvals.VersionsAsync(requests.Select(r => r.Id)),
            Agencies = await _agencyService.GetSummariesAsync(),
            Drawer = drawer
        };
    }

    private async Task<AgencyDrawerModel?> DrawerAsync(int id, string tab, string? list, DateTime? from, DateTime? to)
    {
        var agency = await _agencyService.GetByIdAsync(id);
        if (agency == null) return null;
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone).Date;
        // Ekstre dönemi: varsayılan bu ay (giriş tarihine göre); en çok iki yıl.
        var start = (from ?? new DateTime(today.Year, today.Month, 1)).Date;
        var end = (to ?? start.AddMonths(1).AddDays(-1)).Date;
        if (end < start) (start, end) = (end, start);
        if (end > start.AddYears(2)) end = start.AddYears(2);
        var drawer = new AgencyDrawerModel
        {
            Tab = AgencyPageModel.NormalizeTab(tab, CanManage),
            List = AgencyPageModel.NormalizeList(list),
            Agency = agency,
            Form = new AgencyCreateDto
            {
                Name = agency.Name, Notes = agency.Notes, IsActive = agency.IsActive,
                CanCreateConfirmedReservations = agency.CanCreateConfirmedReservations
            },
            Reservations = await _agencyService.GetPanelReservationsAsync(id, today),
            Statement = await _agencyService.GetStatementAsync(id, start, end),
            ReservationCount = await _agencyService.CountReservationsAsync(id)
        };
        if (CanManage)
            drawer.Rooms = await _context.Rooms.AsNoTracking()
                .Where(r => r.IsActive)
                .OrderBy(r => r.RoomCode)
                .Select(r => new RoomListDto
                {
                    Id = r.Id, RoomCode = r.RoomCode, Name = r.Name, BasePrice = r.BasePrice, Capacity = r.Capacity,
                    IsActive = r.IsActive
                })
                .ToListAsync();
        return drawer;
    }
}
