using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager,Staff")]
[StaffLeastPrivilege]
[RequirePermission("calendar.view")]
public class CalendarController : Controller
{
    private readonly ICalendarService _calendarService;
    private readonly IBlockedDateService _blockedDateService;
    private readonly IRoomService _roomService;
    private readonly ISiteSettingService _settingService;
    private readonly IReservationService _reservationService;
    private readonly IPermissionService _permissionService;
    private readonly ApplicationDbContext _context;
    // Heritage tanım listeleri (kaynak / ödeme yöntemi); DI dışı kurulumda (testler) doğrudan servis.
    private ILookupService Lookups => HttpContext?.RequestServices?.GetService<ILookupService>() ?? new LookupService(_context);
    // Misafir durum e-postası (UpdateDailyStatus); DI dışı kurulumda (testler) servis yoksa bildirim atlanır.
    private IReservationNotificationService? Notifications => HttpContext?.RequestServices?.GetService<IReservationNotificationService>();
    // Otelin bugünü; sunucu UTC'de çalışır (DI dışı kurulumda — testler — sunucu günü).
    private DateTime HotelToday => HttpContext == null ? DateTime.Today : IVA.HotelManagement.Web.Helpers.HotelClock.Today(HttpContext);
    public CalendarController(
        ICalendarService calendarService,
        IBlockedDateService blockedDateService,
        ISiteSettingService settingService,
        IRoomService roomService,
        IReservationService reservationService,
        IPermissionService permissionService,
        ApplicationDbContext context)
    {
        _calendarService = calendarService;
        _blockedDateService = blockedDateService;
        _settingService = settingService;
        _roomService = roomService;
        _reservationService = reservationService;
        _permissionService = permissionService;
        _context = context;
    }

    [StaffAllowed]
    public async Task<IActionResult> Index(int? year, int? month)
    {
        ViewData["ActiveMenu"] = "Calendar";

        var now = HotelToday;
        ViewBag.Year = year ?? now.Year;
        ViewBag.Month = month ?? now.Month;

        var rooms = await _roomService.GetAllRoomsAsync();
        ViewBag.Rooms = rooms.Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToList();

        // Heritage tanım listeleri: hızlı giriş/düzenleme formlarındaki kaynak ve ödeme yöntemi seçenekleri.
        ViewBag.Sources = await Lookups.GetAsync(LookupKind.ReservationSource);
        ViewBag.PaymentMethods = await Lookups.GetAsync(LookupKind.PaymentMethod);

        var settings = await _settingService.GetAllAsync();
        ViewBag.BookingExtranetHotelId = settings.GetValueOrDefault("booking_extranet_hotel_id") ?? string.Empty;
        ViewBag.CanDeleteReservations = User.IsInRole("Admin");
        ViewBag.MaximumChildCount = int.TryParse(settings.GetValueOrDefault("maximum_child_count"), out var maximumChildCount)
            ? Math.Clamp(maximumChildCount, 0, 8)
            : 4;
        ViewBag.ChildMaxAge = ChildPolicy.FromSettings(settings).MaxChildAge;

        return View("~/Views/Admin/Calendar/Index.cshtml");
    }

    // ===== iCAL TAKVİM SENKRONİZASYONU — 06.07.2026'da Doluluk Takvimi'nden
    // ayrı bir sayfaya taşındı (menü reorganizasyonu kapsamında). =====
    [HttpGet]
    [RequireModule(ModuleKeys.IcalSync)]
    public async Task<IActionResult> IcalSettings()
    {
        // Manager rolü için ayrı yetki kontrolü — Admin her zaman görebiliyor.
        // (Index'te de aynı mantık ad-hoc olarak uygulanıyordu, buraya taşındı.)
        if (User.IsInRole("Manager") && !await _permissionService.HasPermissionAsync("Manager", "calendar.ical"))
            return Forbid();

        ViewData["ActiveMenu"] = "IcalSettings";

        var rooms = await _roomService.GetAllRoomsAsync();
        ViewBag.Rooms = rooms.Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToList();

        var settings = await _settingService.GetAllAsync();
        ViewBag.IcalSettings = settings;
        ViewBag.ChannexActive = await _context.Tenants.AsNoTracking()
            .AnyAsync(t => t.Id == _context.CurrentTenantId && t.ChannexWebhookEnabled, HttpContext.RequestAborted);
        ViewBag.OwnershipReview = await ICalSyncService.GetOwnershipReviewAsync(_context, HttpContext.RequestAborted);
        ViewBag.IcalSyncIssues = await _context.ICalSyncIssues.AsNoTracking()
            .Where(i => i.TenantId == _context.CurrentTenantId && !i.IsResolved)
            .OrderBy(i => i.RoomId).ThenBy(i => i.Source).ThenBy(i => i.ExternalId)
            .ToListAsync(HttpContext.RequestAborted);

        return View("~/Views/Admin/Calendar/IcalSettings.cshtml");
    }

    [HttpGet]
    [StaffAllowed]
    public async Task<IActionResult> GetMonthData(int year, int month)
    {
        if (month < 1 || month > 12 || year < 2020 || year > 2035)
            return BadRequest();

        var data = await _calendarService.GetAdminMonthCalendarAsync(year, month);
        return Json(data);
    }

    // ===== GÜN BİLGİ PENCERESİ (26.11.2026) =====
    // Rezervasyonlu güne (ya da rezervasyonu girilmiş Booking/Airbnb kapatmasına) tıklanınca açılan pencerenin içeriği.
    // Bugün sayfasının önizlemesiyle aynı servis (IDashboardApprovalService.PreviewAsync) ve aynı kısmi görünümler
    // (_ReservationPreview / _GroupReservationPreview), takvim kipinde: onay yok, takvim düğmeleri var. Kiracı filtresi
    // başka otelin kimliğini bulamaz (404). Ön büro görür (reservations.view), ama tutar ve Hızlı Düzenle görmez.
    [HttpGet]
    [StaffAllowed]
    [RequirePermission("reservations.view")]
    public async Task<IActionResult> ReservationSheet(int id)
    {
        var approvals = HttpContext?.RequestServices?.GetService<IDashboardApprovalService>();
        if (approvals == null) return NotFound();
        var reservation = await approvals.PreviewAsync(id);
        if (reservation == null) return NotFound();

        ViewBag.SheetContext = "calendar";
        ViewBag.ShowFinance = await CanAsync("dashboard.finance");
        ViewBag.CanApprove = false;
        ViewBag.CanQuickEdit = !StaffAccess.IsStaffOnly(User);
        ViewBag.GuestBadges = HttpContext?.RequestServices?.GetService<IGuestProfileService>() is { } guests
            ? await guests.BadgesAsync(reservation.Rooms.Select(r => r.ReservationId))
            : new Dictionary<int, GuestBadge>();
        return reservation.IsGroup
            ? PartialView("~/Views/Admin/Dashboard/_GroupReservationPreview.cshtml", reservation)
            : PartialView("~/Views/Admin/Dashboard/_ReservationPreview.cshtml", reservation.Rooms.Single());
    }

    // Admin her şeye; Manager rol izniyle (DashboardController ile aynı kural). Ön büro burada hiçbir izni karşılamaz.
    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin")
        || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", permission));

    // Tek gün ve toplu kapatma/açma Fiyatlandırma'nın toplu servisinden geçer (Heritage B-05/B-16): oda kilidi altında,
    // rezervasyonlu, zaten kapalı ve geçmiş geceler atlanır; açma yalnız "Manual" kapatmayı kaldırır, çok günlük satırı böler.
    private IRoomCalendarBulkService Bulk => HttpContext.RequestServices.GetRequiredService<IRoomCalendarBulkService>();

    private static string RowError(BulkCalendarResult result) =>
        string.Join(" ", result.Errors.Select(e => System.Text.RegularExpressions.Regex.Replace(e, @"^Satır \d+: ", "")));

    private Task<BulkCalendarResult> ApplyRangeAsync(BulkCalendarAction action, IReadOnlyList<int> roomIds, DateTime start, DateTime end) =>
        Bulk.ApplyAsync([new BulkCalendarRowDto { RoomIds = roomIds.ToList(), Action = action, StartDate = start.Date, EndDate = end.Date }]);

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BlockDate(int roomId, DateTime date)
    {
        if (date.Date < HotelToday)
            return Json(new { success = false, message = "Geçmiş tarih blokelanamaz." });

        var result = await ApplyRangeAsync(BulkCalendarAction.Close, [roomId], date, date);
        if (!result.Success) return Json(new { success = false, message = RowError(result) });
        if (result.SkippedReserved > 0)
            return Json(new { success = false, message = "Bu gecede rezervasyon var; tarih kapatılamaz." });
        if (result.SkippedAlreadyClosed > 0)
            return Json(new { success = false, message = "Bu tarih zaten kapalı." });
        return Json(new { success = true });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UnblockDate(int roomId, DateTime date)
    {
        // Yalnız bu gece açılır; çok günlük Manuel bloke satırının kalan günleri kapalı kalır.
        var result = await ApplyRangeAsync(BulkCalendarAction.Open, [roomId], date, date);
        if (!result.Success) return Json(new { success = false, message = RowError(result) });
        if (result.ClosuresRemoved == 0)
            return Json(new { success = false, message = "Manuel bloke bulunamadı." });
        return Json(new { success = true });
    }

    // ===== Heritage: TOPLU KAPAT / AÇ (tarih aralığı, çoklu oda; bitiş dahil) =====
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BlockRange(int[] roomIds, DateTime startDate, DateTime endDate)
    {
        if (roomIds == null || roomIds.Length == 0)
            return Json(new { success = false, message = "En az bir oda seçin." });
        if (endDate.Date < startDate.Date)
            return Json(new { success = false, message = "Bitiş tarihi başlangıçtan önce olamaz." });
        if (endDate.Date < HotelToday)
            return Json(new { success = false, message = "Geçmiş aralık kapatılamaz." });

        var result = await ApplyRangeAsync(BulkCalendarAction.Close, roomIds, startDate, endDate);
        if (!result.Success) return Json(new { success = false, message = RowError(result) });

        var msg = $"{result.NightsClosed} gün kapatıldı.";
        var skips = new List<string>();
        if (result.SkippedReserved > 0) skips.Add($"{result.SkippedReserved} rezervasyonlu");
        if (result.SkippedAlreadyClosed > 0) skips.Add($"{result.SkippedAlreadyClosed} zaten kapalı");
        if (result.SkippedPast > 0) skips.Add($"{result.SkippedPast} geçmiş");
        if (skips.Count > 0) msg += " Atlanan: " + string.Join(", ", skips) + ".";
        return Json(new { success = true, message = msg });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UnblockRange(int[] roomIds, DateTime startDate, DateTime endDate)
    {
        if (roomIds == null || roomIds.Length == 0)
            return Json(new { success = false, message = "En az bir oda seçin." });
        if (endDate.Date < startDate.Date)
            return Json(new { success = false, message = "Bitiş tarihi başlangıçtan önce olamaz." });

        var result = await ApplyRangeAsync(BulkCalendarAction.Open, roomIds, startDate, endDate);
        if (!result.Success) return Json(new { success = false, message = RowError(result) });
        return Json(new
        {
            success = true,
            message = result.ClosuresRemoved > 0
                ? $"{result.ClosuresRemoved} günün kapatması kaldırıldı."
                : "Bu aralıkta kaldırılacak manuel kapatma bulunamadı."
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuickReservation(
        int roomId, DateTime checkIn, DateTime checkOut,
        string guestName, string? guestPhone, int guestCount, int childCount, string? source, string? paymentMethod,
        decimal totalPrice, decimal paidAmount, string? notes, List<int>? childAges = null, bool confirmStayRules = false)
    {
        source ??= ReservationSources.Direct;
        paymentMethod ??= PaymentMethods.Cash;
        if (string.IsNullOrWhiteSpace(guestName))
            return Json(new { success = false, message = "Misafir adı zorunludur." });

        if (guestCount < 1)
            return Json(new { success = false, message = "Kişi sayısı en az 1 olmalıdır." });

        var maximumChildCount = await GetMaximumChildCountAsync();
        if (childCount < 0 || childCount > maximumChildCount)
            return Json(new { success = false, message = $"Çocuk sayısı 0-{maximumChildCount} arasında olmalıdır." });
        var ageError = (await ChildPolicy.LoadAsync(_settingService)).ValidateAgesTr(childAges, childCount);
        if (ageError != null)
            return Json(new { success = false, message = ageError });

        if (checkOut <= checkIn)
            return Json(new { success = false, message = "Çıkış tarihi giriş tarihinden sonra olmalıdır." });

        // Heritage: kalış kuralı panelde uyarıdır; betik yetkiliye sorup confirmStayRules ile yeniden gönderir.
        if (!confirmStayRules && await StayRuleWarningAsync(roomId, checkIn, checkOut) is { } stayWarning)
            return Json(new { success = false, code = "StayRule", message = stayWarning });

        if (!await Lookups.ExistsAsync(LookupKind.ReservationSource, source))
            return Json(new { success = false, message = "Geçerli bir kaynak seçin." });
        if (!await Lookups.ExistsAsync(LookupKind.PaymentMethod, paymentMethod))
            return Json(new { success = false, message = "Geçerli bir ödeme yöntemi seçin." });

        var finalNotes = string.IsNullOrWhiteSpace(notes) ? "Takvimden hızlı giriş" : notes.Trim();

        var dto = new ReservationCreateDto
        {
            RoomId = roomId,
            CheckInDate = checkIn,
            CheckOutDate = checkOut,
            GuestName = guestName,
            GuestPhone = guestPhone,
            GuestCount = guestCount,
            ChildCount = childCount,
            ChildAges = childAges,
            Source = source,
            PaymentMethod = paymentMethod,
            TotalPriceOverride = totalPrice,
            IsAdminOverride = true,
            Notes = finalNotes
        };

        var (success, error, reservationId) = await _reservationService.CreateReservationAsync(dto);
        if (!success)
            return Json(new { success = false, message = error });

        if (reservationId.HasValue)
        {
            var editDto = new ReservationEditDto
            {
                Id = reservationId.Value,
                RoomId = roomId,
                CheckInDate = checkIn,
                CheckOutDate = checkOut,
                GuestName = guestName,
                GuestPhone = guestPhone,
                GuestCount = guestCount,
                ChildCount = childCount,
                ChildAges = childAges,
                Source = source,
                PaymentMethod = paymentMethod,
                Status = ReservationStatus.Confirmed,
                Currency = "TL",
                TotalPrice = totalPrice,
                PaidAmount = paidAmount,
                Notes = finalNotes,
                IsAdminOverride = true
            };
            await _reservationService.UpdateReservationAsync(editDto);

            // Heritage: hızlı girişteki ödenen tutar tahsilat defterine ilk satır olarak yazılır.
            if (paidAmount > 0 && HttpContext?.RequestServices?.GetService<IPaymentLedgerService>() is { } ledger)
            {
                var (paidOk, paidError) = await ledger.CollectAsync(reservationId.Value, paidAmount, paymentMethod,
                    HotelToday, "Alınan ön ödeme", User.Identity?.Name);
                if (!paidOk)
                    return Json(new { success = true, reservationId, message = $"Rezervasyon oluşturuldu, ancak ödeme kaydedilemedi: {paidError}" });
            }
        }

        return Json(new { success = true, reservationId = reservationId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuickEdit(
        int reservationId, DateTime checkIn, DateTime checkOut,
        string guestName, string? guestPhone, int guestCount, int childCount, string? source, string? paymentMethod,
        decimal totalPrice, decimal paidAmount, int status, string? notes, string? version = null,
        List<int>? childAges = null, bool confirmStayRules = false)
    {
        if (string.IsNullOrWhiteSpace(guestName))
            return Json(new { success = false, message = "Misafir adı zorunludur." });

        if (guestCount < 1)
            return Json(new { success = false, message = "Kişi sayısı en az 1 olmalıdır." });

        var maximumChildCount = await GetMaximumChildCountAsync();
        if (childCount < 0 || childCount > maximumChildCount)
            return Json(new { success = false, message = $"Çocuk sayısı 0-{maximumChildCount} arasında olmalıdır." });

        var existing = await _reservationService.GetForEditAsync(reservationId);
        if (existing == null)
            return Json(new { success = false, message = "Rezervasyon bulunamadı." });
        var ageError = (await ChildPolicy.LoadAsync(_settingService)).ValidateAgesTr(childAges, childCount,
            allowMissing: childCount == existing.ChildCount && existing.ChildAges is not { Count: > 0 });
        if (ageError != null)
            return Json(new { success = false, message = ageError });

        bool isExternalSource = existing.Source == ReservationSources.Booking
                              || existing.Source == ReservationSources.Airbnb;

        var finalCheckIn = isExternalSource ? existing.CheckInDate : checkIn;
        var finalCheckOut = isExternalSource ? existing.CheckOutDate : checkOut;
        var finalSource = isExternalSource ? existing.Source : source ?? existing.Source;
        var finalPayment = isExternalSource ? existing.PaymentMethod : paymentMethod ?? existing.PaymentMethod;
        // Değişmeyen değer pasif ya da tanımı silinmiş olsa da kabul edilir (Heritage).
        if (finalSource != existing.Source && !await Lookups.ExistsAsync(LookupKind.ReservationSource, finalSource))
            return Json(new { success = false, message = "Geçerli bir kaynak seçin." });
        if (finalPayment != existing.PaymentMethod && !await Lookups.ExistsAsync(LookupKind.PaymentMethod, finalPayment))
            return Json(new { success = false, message = "Geçerli bir ödeme yöntemi seçin." });
        var finalStatus = isExternalSource ? existing.Status : (ReservationStatus)status;

        if (!isExternalSource && finalCheckOut <= finalCheckIn)
            return Json(new { success = false, message = "Çıkış tarihi giriş tarihinden sonra olmalıdır." });

        // Oda/tarih değiştiyse kalış kuralı sorulur (dış kaynaklı kayıtta tarih zaten değişmez).
        if (!confirmStayRules && (finalCheckIn.Date != existing.CheckInDate.Date || finalCheckOut.Date != existing.CheckOutDate.Date)
            && await StayRuleWarningAsync(existing.RoomId, finalCheckIn, finalCheckOut) is { } stayWarning)
            return Json(new { success = false, code = "StayRule", message = stayWarning });

        var editDto = new ReservationEditDto
        {
            Id = reservationId,
            RoomId = existing.RoomId,
            CheckInDate = finalCheckIn,
            CheckOutDate = finalCheckOut,
            GuestName = guestName,
            GuestPhone = guestPhone ?? existing.GuestPhone,
            GuestCount = guestCount,
            ChildCount = childCount,
            ChildAges = childAges,
            Source = finalSource,
            PaymentMethod = finalPayment,
            Status = finalStatus,
            Currency = "TL",
            TotalPrice = totalPrice,
            PaidAmount = paidAmount,
            Notes = notes ?? existing.Notes,
            IsAdminOverride = true,
            // The version the modal was opened with (a string: ticks exceed JavaScript's safe integers). Without it the
            // version read at the start of this request is used, so the room/dates copied from it are never stale.
            Version = long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var modalVersion)
                ? modalVersion : existing.Version
        };

        var (success, error) = await _reservationService.UpdateReservationAsync(editDto);
        if (!success)
            return Json(new { success = false, message = error });

        var kbsNote = await KbsAutoNotify.AfterStatusChangeAsync(HttpContext, reservationId, existing.Status, finalStatus);
        return Json(new { success = true, kbsNote });
    }

    [HttpPost]
    [Authorize(Roles = "Admin")]
    [RequirePermission("reservations.delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuickDelete(int reservationId)
    {
        var existing = await _reservationService.GetForEditAsync(reservationId);
        if (existing == null)
            return Json(new { success = false, message = "Rezervasyon bulunamadı." });

        if (existing.Source == ReservationSources.Booking || existing.Source == ReservationSources.Airbnb)
            return Json(new { success = false, message = "Bu rezervasyon dış platformdan (Booking/Airbnb) geldiği için takvimden silinemez." });

        var (success, error) = await _reservationService.DeleteAsync(reservationId);
        if (!success)
            return Json(new { success = false, message = error });

        return Json(new { success = true });
    }

    private Task<string?> StayRuleWarningAsync(int roomId, DateTime checkIn, DateTime checkOut) =>
        HttpContext?.RequestServices?.GetService<IStayRuleService>()?.PanelWarningAsync(roomId, checkIn, checkOut)
            ?? Task.FromResult<string?>(null);

    private async Task<int> GetMaximumChildCountAsync()
    {
        var value = await _settingService.GetValueAsync("maximum_child_count");
        return int.TryParse(value, out var maximum) ? Math.Clamp(maximum, 0, 8) : 4;
    }

    // ===== iCAL — yetki kontrolü =====
    [HttpPost("UpdateIcalUrls")]
    [ValidateAntiForgeryToken]
    [RequirePermission("calendar.ical")]
    [RequireModule(ModuleKeys.IcalSync)]
    public async Task<IActionResult> UpdateIcalUrls(IFormCollection form)
    {
        try
        {
            var values = form.Keys.Where(k => k.StartsWith("ical_", StringComparison.Ordinal))
                .ToDictionary(k => k, k => form[k].ToString(), StringComparer.Ordinal);
            var result = await _roomService.UpdateIcalSettingsAsync(values);
            TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
                ? "Takvim bağlantısı ayarları kaydedildi." : result.Error;
        }
        catch (ChannexStagingException ex) { TempData["ErrorMessage"] = this.ChannelProblem(ex); }
        return Redirect("/Admin/Calendar/IcalSettings");
    }

    [HttpPost("UpdateIcalSyncInterval")]
    [ValidateAntiForgeryToken]
    [RequirePermission("calendar.ical")]
    [RequireModule(ModuleKeys.IcalSync)]
    public async Task<IActionResult> UpdateIcalSyncInterval(int minutes)
    {
        if (minutes < 5) minutes = 5;
        if (minutes > 1440) minutes = 1440;
        await _settingService.SetValueAsync("ical_sync_interval_minutes", minutes.ToString());
        TempData["SuccessMessage"] = $"Takvimler {minutes} dakikada bir otomatik güncellenecek.";
        return Redirect("/Admin/Calendar/IcalSettings");
    }

    // ===== SENKRONIZASYON LİMİTLERİ (ay) — 06.07.2026'da /Admin/SiteSettings'ten taşındı =====
    [HttpPost("UpdateSyncLimits")]
    [ValidateAntiForgeryToken]
    [RequirePermission("calendar.ical")]
    [RequireModule(ModuleKeys.IcalSync)]
    public async Task<IActionResult> UpdateSyncLimits(int syncMonths)
    {
        // Tek genel limit (16.11.2026, IcalSyncWindow): bütün iCal bağlantıları için; eski kanal bazlı anahtarlar yazılmaz.
        await _settingService.SetValueAsync(IcalSyncWindow.SettingKey, IcalSyncWindow.Clamp(syncMonths).ToString(System.Globalization.CultureInfo.InvariantCulture));

        TempData["SuccessMessage"] = "Takvim kontrol aralığı kaydedildi.";
        return Redirect("/Admin/Calendar/IcalSettings");
    }

    [HttpPost("SyncIcal")]
    [ValidateAntiForgeryToken]
    [RequirePermission("calendar.ical")]
    [RequireModule(ModuleKeys.IcalSync)]
    public async Task<IActionResult> SyncIcal([FromServices] IServiceProvider serviceProvider)
    {
        var icalService = serviceProvider.GetRequiredService<ICalSyncService>();
        try
        {
            var result = await icalService.SyncNowAsync(HttpContext.RequestAborted);
            if (result.Warnings.Count > 0)
                TempData["WarningMessage"] = $"Takvim güncellemesi kısmen tamamlandı; atlanan bağlantılar var. Tamamlanan bağlantı: {result.CompletedFeeds}, uyarı: {result.Warnings.Count}. "
                    + string.Join(" ", result.Warnings.Take(3));
            else
                TempData["SuccessMessage"] = $"Takvimler güncellendi. İşlenen bağlantı: {result.CompletedFeeds}.";
        }
        catch (InvalidOperationException ex)
        {
            TempData["ErrorMessage"] = ex.Message;
        }
        return Redirect("/Admin/Calendar/IcalSettings");
    }


    // 16.11.2026: takvimdeki "Günlük Konaklama Durumu" bölümü kaldırıldı; bu uç noktayı artık Bugün sayfasının günlük durum
    // kartı çağırır (js/pages/admin-dashboard-daily.js): bugün → giriş, bugün çıkanlar dünkü gece üzerinden → çıkış.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [StaffAllowed]
    public async Task<IActionResult> UpdateDailyStatus(int id, int newStatus, string? date)
    {
        var selectedDate = date != null && DateTime.TryParse(date, out var parsedDate)
            ? parsedDate.Date
            : HotelToday;

        var reservation = await _reservationService.GetForEditAsync(id);
        if (reservation == null)
            return Json(new { success = false, message = "Rezervasyon bulunamadı." });

        if (!(reservation.CheckInDate.Date <= selectedDate && reservation.CheckOutDate.Date > selectedDate))
            return Json(new { success = false, message = "Seçili tarih bu rezervasyonun konaklama aralığında değil." });

        var status = (ReservationStatus)newStatus;
        // Staff may only check guests in/out from the daily view; cancelling stays with Admin/Manager.
        if (StaffAccess.IsStaffOnly(User) && !StaffAccess.Statuses.Contains(status))
            return Json(new { success = false, message = "Bu işlem için yetkiniz yok; personel yalnız giriş/çıkış yapabilir." });
        var today = HotelToday;
        var isExternalSource = reservation.Source == ReservationSources.Booking
                            || reservation.Source == ReservationSources.Airbnb
                            || reservation.Source == ReservationSources.Hotels;

        if (selectedDate < today && status != ReservationStatus.CheckedOut)
            return Json(new { success = false, message = "Geçmiş tarihlerde sadece çıkış yap aksiyonu kullanılabilir." });

        if (selectedDate == today && status != ReservationStatus.CheckedIn)
            return Json(new { success = false, message = "Bugünkü kayıtlarda sadece giriş yap aksiyonu kullanılabilir." });

        if (selectedDate > today)
        {
            if (status != ReservationStatus.Cancelled)
                return Json(new { success = false, message = "Gelecek tarihli kayıtlarda sadece iptal aksiyonu kullanılabilir." });

            if (isExternalSource)
                return Json(new { success = false, message = "Booking, Airbnb veya Hotels kaynaklı rezervasyonlar takvimden iptal edilemez." });
        }

        // The service checks source -> target on the current record (Staff: check-in/out of confirmed stays only).
        var (success, error) = await _reservationService.UpdateStatusAsync(id, status, StaffAccess.Actor(User));
        if (!success)
            return Json(new { success = false, message = error });

        // Misafire durum e-postası: rezervasyon detayındaki UpdateStatus ile aynı yol ve koşullar.
        await ReservationStatusNotify.AfterStatusChangeAsync(Notifications, id, reservation.Status.ToString(), status);
        var kbsNote = await KbsAutoNotify.AfterStatusChangeAsync(HttpContext, id, reservation.Status, status);
        return Json(new { success = true, kbsNote });
    }
}
