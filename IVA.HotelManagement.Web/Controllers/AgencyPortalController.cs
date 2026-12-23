using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Helpers;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;

namespace IVA.HotelManagement.Web.Controllers;

// Tenant-aware: business data is tenant-filtered by the DbContext, and the agency session is bound to
// the resolved hotel (a session from one hotel is not accepted on another). Works in single-tenant mode
// (compat tenant) and under multi-tenant hosting (public tenant resolved from the host).
[RequireModule(ModuleKeys.Agency)]
[Authorize(AuthenticationSchemes = AgencyPortalSession.Scheme)]
[Route("Agency")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AgencyPortalController : Controller
{
    private readonly IAgencyService _agencyService;
    private readonly ICalendarService _calendarService;
    private readonly IRoomService _roomService;
    private readonly IReservationNotificationService _notificationService;
    private readonly ApplicationDbContext _context;
    private readonly IMailConfigurationService _mailConfiguration;
    private readonly ITenantContext _tenant;

    public AgencyPortalController(
        IAgencyService agencyService,
        ICalendarService calendarService,
        IRoomService roomService,
        IReservationNotificationService notificationService,
        ApplicationDbContext context,
        IMailConfigurationService mailConfiguration,
        ITenantContext tenant)
    {
        _agencyService = agencyService;
        _calendarService = calendarService;
        _roomService = roomService;
        _notificationService = notificationService;
        _context = context;
        _mailConfiguration = mailConfiguration;
        _tenant = tenant;
    }

    // ===== SESSION HELPER =====
    private int? GetAgencyId()
        => AgencyPortalSession.ResolveAgencyId(User, _tenant.Tenant.Id);

    private async Task<int?> GetActiveAgencyIdAsync()
    {
        var agencyId = GetAgencyId();
        return agencyId.HasValue && await _context.Agencies.AsNoTracking()
            .AnyAsync(a => a.Id == agencyId.Value && a.IsActive) ? agencyId : null;
    }

    private string? GetAgentName()
    {
        return User.FindFirstValue(ClaimTypes.Name);
    }

    private string? GetAgentPhone()
    {
        return User.FindFirstValue(ClaimTypes.MobilePhone);
    }

    // ===== LOGIN =====
    [HttpGet("Login")]
    [AllowAnonymous]
    public IActionResult Login()
    {
        if (GetAgencyId().HasValue)
            return RedirectToAction(nameof(Index));

        return View("~/Views/Agency/Login.cshtml");
    }

    [HttpPost("Login")]
    [AllowAnonymous]
    [EnableRateLimiting("agencyLoginByIp")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Login(string phone, string password)
    {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrEmpty(password))
        {
            ViewBag.Error = "Telefon numarası veya şifre hatalı; hesabınız girişe kapalı olabilir.";
            return View("~/Views/Agency/Login.cshtml");
        }

        var (agency, agencyUser) = await _agencyService.LoginAsync(phone.Trim(), password);
        if (agency == null)
        {
            ViewBag.Error = "Telefon numarası veya şifre hatalı; hesabınız girişe kapalı olabilir.";
            return View("~/Views/Agency/Login.cshtml");
        }

        HttpContext.Session.Clear();
        await HttpContext.SignInAsync(AgencyPortalSession.Scheme, AgencyPortalSession.Principal(_tenant.Tenant.Id, agencyUser!),
            new AuthenticationProperties { IsPersistent = false, AllowRefresh = false });

        return RedirectToAction(nameof(Index));
    }

    // ===== LOGOUT =====
    [HttpPost("Logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        if (GetAgencyId() is int agencyId && int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            await _agencyService.RevokeSessionsAsync(agencyId, userId);
        await HttpContext.SignOutAsync(AgencyPortalSession.Scheme);
        HttpContext.Session.Clear();
        return RedirectToAction(nameof(Login));
    }

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(string? tab, string? filter, [FromServices] ISiteSettingService settingsService)
    {
        var agency = GetAgencyId() is int id ? await _agencyService.GetByIdAsync(id) : null;
        if (agency is not { IsActive: true })
        {
            await HttpContext.SignOutAsync(AgencyPortalSession.Scheme);
            return RedirectToAction(nameof(Login));
        }

        var today = DateTime.Today;
        var settings = await settingsService.GetAllAsync();
        var reservationsTab = tab == "reservations";
        SetPortalHeader(agency.Name, reservationsTab ? "reservations" : "search");
        var model = new AgencyPortalViewModel
        {
            Today = today,
            MaxChildAge = ChildPolicy.FromSettings(settings).MaxChildAge,
            MaxChildren = ReservationController.GetMaximumChildCount(settings),
            AutoConfirm = agency.CanCreateConfirmedReservations,
            ApprovalHours = AgencyApprovalTimeout.Hours(settings),
            Filter = filter is "past" or "cancelled" ? filter : "upcoming"
        };

        if (reservationsTab)
        {
            var reservations = await _agencyService.GetReservationsAsync(agency.Id, includeCancelled: true);
            model.Reservations = model.Filter switch
            {
                "cancelled" => reservations.Where(r => r.Status == nameof(ReservationStatus.Cancelled))
                    .OrderByDescending(r => r.CheckInDate).ToList(),
                "past" => reservations.Where(r => r.Status != nameof(ReservationStatus.Cancelled) && r.CheckOutDate < today)
                    .OrderByDescending(r => r.CheckInDate).ToList(),
                _ => reservations.Where(r => r.Status != nameof(ReservationStatus.Cancelled) && r.CheckOutDate >= today)
                    .OrderBy(r => r.CheckInDate).ToList()
            };
            if (model.Reservations.Any(AgencyPortalViewModel.CanEdit))
            {
                model.EditRooms = (await _roomService.GetAllActiveRoomsAsync("tr")).ToList();
                model.EditPlans = await RatePlanOffers.OrderedActive(_context.RatePlans.AsNoTracking())
                    .Select(p => new ActiveRatePlan(p.Id, p.Name, p.Name, p.AdjustmentPercent, p.NonRefundable, p.BoardType, p.IncludesNote)).ToListAsync();
            }
        }

        return View("~/Views/Agency/Index.cshtml", model);
    }

    [HttpGet("Search")]
    public async Task<IActionResult> Search(
        DateTime checkIn, DateTime checkOut, int guestCount, int childCount, [FromQuery] List<int>? childAges,
        [FromServices] ISiteSettingService settingsService, [FromServices] IStayRuleService stayRules,
        [FromServices] IReservationService reservations)
    {
        if (await GetActiveAgencyIdAsync() is not int agencyId)
            return NotFound();

        checkIn = checkIn.Date;
        checkOut = checkOut.Date;
        var today = DateTime.Today;
        var settings = await settingsService.GetAllAsync();
        if (!ModelState.IsValid || checkIn < today || checkIn > today.AddYears(2) || checkOut <= checkIn
            || checkOut == DateTime.MaxValue.Date || guestCount is < 1 or > ReservationController.MaxBookingGuests
            || childCount < 0 || childCount > ReservationController.GetMaximumChildCount(settings))
            return BadRequest(new { error = "Tarihleri ve kişi sayılarını kontrol edin." });

        var ageError = ChildPolicy.FromSettings(settings).ValidateAgesTr(childAges, childCount);
        if (ageError != null)
            return BadRequest(new { error = ageError });

        var rooms = (await _roomService.GetAllActiveRoomsAsync("tr"))
            .Where(room => room.Capacity >= guestCount && room.MaxChildren >= childCount).ToList();
        var checks = await stayRules.CheckAsync(rooms.Select(room => room.Id).ToList(), checkIn, checkOut);
        var available = new List<object>();
        foreach (var room in rooms)
        {
            if ((checks.TryGetValue(room.Id, out var check) && !check.Ok)
                || !await reservations.IsRoomAvailableAsync(room.Id, checkIn, checkOut))
                continue;

            var quote = await _agencyService.CalculatePriceAsync(agencyId, room.Id, checkIn, checkOut, guestCount, null);
            if (!quote.Success) return BadRequest(new { error = quote.Error });
            var cover = RoomGrouping.Cover(room);
            var image = cover?.FilePath ?? room.ImageUrl;
            var hasImage = !string.IsNullOrWhiteSpace(image);
            available.Add(new
            {
                room.Id, room.Name, room.Capacity, room.MaxChildren,
                facts = RoomGrouping.Facts(room),
                image = hasImage ? MediaUrl.Image(image, 640, 480) : null,
                imageSrcSet = hasImage ? $"{MediaUrl.Image(image, 480, 360)} 480w, {MediaUrl.Image(image, 640, 480)} 640w, {MediaUrl.Image(image, 960, 720)} 960w" : null,
                imageAlt = cover?.AltText ?? room.Name,
                amenities = RoomGrouping.Amenities(room).Select(a => new { a.Name, a.IconClass }),
                total = quote.Total,
                options = quote.Options
            });
        }
        return Json(new { nights = (checkOut - checkIn).Days, rooms = available });
    }

    [HttpGet("Statement")]
    public async Task<IActionResult> Statement(DateTime? from, DateTime? to)
    {
        if (await GetActiveAgencyIdAsync() is not int agencyId)
            return NotFound();

        var today = HotelClock.Today(HttpContext);
        var start = from?.Date ?? new DateTime(today.Year, today.Month, 1);
        var end = to?.Date ?? new DateTime(today.Year, today.Month, DateTime.DaysInMonth(today.Year, today.Month));
        if (!ModelState.IsValid || start > end || end == DateTime.MaxValue.Date)
        {
            TempData["ErrorMessage"] = "Ekstre dönemi için geçerli bir başlangıç ve bitiş tarihi seçin.";
            return RedirectToAction(nameof(Statement));
        }

        var statement = await _agencyService.GetStatementAsync(agencyId, start, end);
        if (statement == null)
            return NotFound();

        SetPortalHeader(statement.AgencyName, "statement");
        return View("~/Views/Agency/Statement.cshtml", statement);
    }

    private void SetPortalHeader(string name, string section)
    {
        ViewData["AgencyName"] = name;
        ViewData["AgencyUserName"] = GetAgentName();
        ViewData["AgencySection"] = section;
    }

    // ===== TAKVİM VERİSİ =====
    [HttpGet("CalendarData")]
    public async Task<IActionResult> CalendarData(int roomId, int year, int month)
    {
        var agencyId = await GetActiveAgencyIdAsync();
        if (!agencyId.HasValue)
            return NotFound();

        if (month < 1 || month > 12 || year < 2020 || year > 2035)
            return BadRequest();

        var data = await _calendarService.GetPublicRoomCalendarAsync(roomId, year, month);
        return Json(data);
    }

    // ===== FİYAT HESAPLA =====
    [HttpGet("CalculatePrice")]
    public async Task<IActionResult> CalculatePrice(
        int roomId, string checkIn, string checkOut, int guestCount, int? ratePlanId)
    {
        var agencyId = await GetActiveAgencyIdAsync();
        if (!agencyId.HasValue)
            return NotFound();

        if (!ModelState.IsValid || !DateTime.TryParse(checkIn, out var checkInDate) ||
            !DateTime.TryParse(checkOut, out var checkOutDate) ||
            checkOutDate.Date <= checkInDate.Date || guestCount < 1)
            return BadRequest();

        if (!await _context.Rooms.AnyAsync(r => r.Id == roomId && r.IsActive))
            return NotFound();

        var quote = await _agencyService.CalculatePriceAsync(
            agencyId.Value, roomId, checkInDate.Date, checkOutDate.Date, guestCount, ratePlanId);
        if (!quote.Success) return BadRequest(new { error = quote.Error });

        var nights = (checkOutDate.Date - checkInDate.Date).Days;

        return Json(new { total = quote.Total, nights, options = quote.Options });
    }

    // ===== ADMIN E-POSTA LİSTESİ =====
    // ⚠️ 06.07.2026'da düzeltildi: Önceden burada ASP.NET Identity'deki "Admin" rolüne
    // sahip kullanıcıların Users tablosundaki Email alanı kullanılıyordu (hangi admin
    // hesabının e-postası her neyse). Bu, appsettings'teki SmtpSettings.AdminEmail
    // listesinden bağımsızdı ve yanlış/geçersiz bir domain'e (admin@example.com)
    // mail gitmesine yol açıyordu. Artık diğer tüm bildirimlerle (iCal, vs.) aynı
    // kaynağı — appsettings'teki "SmtpSettings:AdminEmail" listesini — kullanıyor.
    private async Task NotifyAdminsAsync(int reservationId, bool autoConfirmed)
    {
        var reservation = await _context.Reservations
            .Include(r => r.Room)
            .Include(r => r.Agency)
            .FirstOrDefaultAsync(r => r.Id == reservationId);
        if (reservation == null) return;

        var agencyName = reservation.Agency?.Name;
        var adminEmails = (await _mailConfiguration.GetSettingsAsync()).GetAdminEmails();

        foreach (var adminEmail in adminEmails)
        {
            await _notificationService.SendAgencyReservationNotificationAsync(
                adminEmail, agencyName ?? "", reservation.Room.Name,
                reservation.CheckInDate, reservation.CheckOutDate, reservation.GuestName,
                reservation.GuestCount, reservation.BreakfastIncluded, reservation.Id, autoConfirmed);
        }
    }

    // ===== REZERVASYON YAP =====
    [HttpPost("Reserve")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reserve(AgencyReservationCreateDto dto)
    {
        var agencyId = GetAgencyId();
        if (!agencyId.HasValue)
            return RedirectToAction(nameof(Login));

        if (!ModelState.IsValid)
        {
            TempData["ErrorMessage"] = "Rezervasyon bilgilerini kontrol edin.";
            return RedirectToAction(nameof(Index));
        }

        var (success, error, reservationId, autoConfirmed) = await _agencyService
            .CreateReservationAsync(agencyId.Value, dto, GetAgentName(), GetAgentPhone());

        if (!success)
        {
            TempData["ErrorMessage"] = error;
            return RedirectToAction(nameof(Index));
        }

        // The committed result determines the approval request or confirmation information.
        try
        {
            if (reservationId.HasValue)
                await NotifyAdminsAsync(reservationId.Value, autoConfirmed);
        }
        catch { /* mail hatası rezervasyonu etkilemesin */ }

        TempData["SuccessMessage"] = autoConfirmed ? "Rezervasyonunuz oluşturuldu ve onaylandı." : "Talebiniz otele iletildi. Otel onaylayınca Rezervasyonlarım bölümünde 'Onaylandı' görünecek.";
        return RedirectToAction(nameof(Index));
    }

    // ===== REZERVASYON İPTAL =====
    [HttpPost("Cancel/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancel(int id, string? filter)
    {
        var agencyId = GetAgencyId();
        if (!agencyId.HasValue)
            return RedirectToAction(nameof(Login));

        var (success, error) = await _agencyService.CancelReservationAsync(agencyId.Value, id);

        TempData[success ? "SuccessMessage" : "ErrorMessage"] =
            success ? "Rezervasyon iptal edildi." : error;

        return RedirectToAction(nameof(Index), new { tab = "reservations", filter });
    }

    // ===== REZERVASYON GÜNCELLE =====
    [HttpPost("Update/{id}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update(int id, AgencyReservationUpdateDto dto, string? filter)
    {
        var agencyId = GetAgencyId();
        if (!agencyId.HasValue)
            return RedirectToAction(nameof(Login));

        if (!ModelState.IsValid)
        {
            TempData["ErrorMessage"] = "Rezervasyon bilgilerini kontrol edin.";
            return RedirectToAction(nameof(Index), new { tab = "reservations", filter });
        }

        var (success, error, autoConfirmed) = await _agencyService.UpdateReservationAsync(agencyId.Value, id, dto);

        if (!success)
        {
            TempData["ErrorMessage"] = error;
            return RedirectToAction(nameof(Index), new { tab = "reservations", filter });
        }

        // A grant held through commit also applies to reservation changes.
        try
        {
            await NotifyAdminsAsync(id, autoConfirmed);
        }
        catch { /* mail hatası güncellemeyi etkilemesin */ }

        TempData["SuccessMessage"] = autoConfirmed ? "Rezervasyon güncellendi ve onaylandı." : "Rezervasyon güncellendi, otel onayı yeniden bekleniyor.";
        return RedirectToAction(nameof(Index), new { tab = "reservations", filter });
    }

    // ===== ODA DETAY (foto/video) =====
    [HttpGet("RoomDetail/{id}")]
    public async Task<IActionResult> RoomDetail(int id)
    {
        var agencyId = GetAgencyId();
        if (!agencyId.HasValue)
            return Unauthorized();

        var lang = HttpContext.Items["Lang"]?.ToString() ?? "tr";
        var room = await _roomService.GetRoomDetailAsync(id, lang);
        if (room == null)
            return NotFound();

        return Json(room);
    }
}
