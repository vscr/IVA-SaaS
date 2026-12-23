using Microsoft.Extensions.DependencyInjection;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin,Manager,Staff")]
[StaffLeastPrivilege]
[Route("Admin/[controller]")]
public partial class ReservationManagementController : Controller
{
    private readonly IReservationService _reservationService;
    private readonly IRoomService _roomService;
    private readonly IRoomPricingService _pricingService;
    private readonly IReservationNotificationService _notificationService; 
    private readonly ISiteSettingService _settingService;
    private readonly IReservationExcelExportService _excelExportService;
    private readonly IPaymentManagementService _paymentManagementService;
    private readonly IPermissionService _permissionService;
    private readonly IRatePlanService? _ratePlans;

    public ReservationManagementController(
        IReservationService reservationService,
        IRoomService roomService,
        IRoomPricingService pricingService,
        IReservationNotificationService notificationService,
        ISiteSettingService settingService,
        IReservationExcelExportService excelExportService,
        IPaymentManagementService paymentManagementService,
        IPermissionService permissionService,
        IRatePlanService? ratePlans = null)
    {
        _reservationService = reservationService;
        _roomService = roomService;
        _pricingService = pricingService;
        _notificationService = notificationService;
        _settingService = settingService;
        _excelExportService = excelExportService;
        _paymentManagementService = paymentManagementService;
        _permissionService = permissionService;
        _ratePlans = ratePlans;
    }

    [HttpGet("")]
    [RequirePermission("reservations.view")]
    [StaffAllowed]
    public async Task<IActionResult> Index(ReservationFilterDto filter)
    {
        // Adresten gelen sayfa/sayfa boyutu sınırlanır; filtre daralınca eski sayfa numarası boş sayfa
        // göstermesin, son sayfaya düşülür (Heritage T3b).
        if (filter.Page < 1) filter.Page = 1;
        if (filter.PageSize is < 1 or > 100) filter.PageSize = 20;
        var result = await _reservationService.GetFilteredReservationsAsync(filter);
        if (result.Items.Count == 0 && filter.Page > 1 && result.TotalCount > 0)
        {
            filter.Page = result.TotalPages;
            result = await _reservationService.GetFilteredReservationsAsync(filter);
        }
        ViewBag.Filter = filter;
        // Satır işlemleri ve boş durumdaki "Yeni Rezervasyon" yalnız yetkiliye gösterilir; ön büro (Staff) yalnız
        // giriş/çıkış yapar (StaffAccess), sunucu UpdateStatus'ta yine denetler.
        ViewBag.CanEdit = await CanAsync("reservations.edit");
        ViewBag.CanCreate = await CanAsync("reservations.create");
        ViewBag.CanChangeStatus = (bool)ViewBag.CanEdit || StaffAccess.IsStaffOnly(User);

        // Sıralama/sayfalama AJAX ile: yalnız liste parçası döner (filtre açılır listeleri sorgulanmaz).
        if (AjaxRequest.IsLegacyAjax(Request))
            return PartialView("~/Views/Admin/Reservations/_ReservationListPartial.cshtml", result);

        if (filter.PaymentStatus == PaymentFilterOption.Incomplete)
        {
            var totals = await _reservationService.GetFilteredPaymentTotalsAsync(filter);
            ViewBag.FilteredTotalPrice = totals.TotalPrice;
            ViewBag.FilteredRemainingPayment = totals.RemainingPayment;
        }

        await PopulateFilterDropdowns();
        return View("~/Views/Admin/Reservations/Index.cshtml", result);
    }

    // Admin her şeye; Manager rol izniyle (Detail'deki ödeme yetkisiyle aynı kalıp).
    private async Task<bool> CanAsync(string permission) =>
        User.IsInRole("Admin")
        || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", permission));

    // Listeden taşınan returnUrl'i açık yönlendirmeye karşı doğrular (yalnız yerel adres).
    private string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl)
            ? returnUrl
            : ReservationListQuery.ListPath;

    // ===== EXCEL EXPORT — 06.07.2026 eklendi. Aynı filtreleri kullanır, sayfalamayı yok sayar. =====
    [HttpGet("Export")]
    [RequirePermission("reservations.view")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Export(ReservationFilterDto filter)
    {
        var bytes = await _excelExportService.ExportToExcelAsync(filter);
        var fileName = $"rezervasyonlar_{DateTime.Now:yyyyMMdd_HHmm}.xlsx";
        return File(bytes,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            fileName);
    }

    // ===== ONAY BEKLEYENLER — Acente A-a: "Acenteler" sayfasının onay bölümüne taşındı =====
    // Eski adres (yer imleri, eski e-postalardaki ?highlightId=) yeni sayfaya yönlenir; talep kartı vurgulanır.
    [HttpGet("Approvals")]
    [RequirePermission("reservations.edit")]
    [RequireModule(ModuleKeys.Agency)]
    public IActionResult Approvals(int? highlightId) =>
        Redirect(highlightId is { } id ? "/Admin/Agency?highlight=" + id : "/Admin/Agency");

    // Acente A-0: onay genel UpdateStatus yerine sürüm kontrollü serviste (DashboardApprovalService). Sayfa açıldıktan
    // sonra talep değiştiyse (acente düzenledi, iptal etti, başka biri onayladı) onaylanmaz ve açık mesaj gösterilir.
    // Acente A-a: yeni sayfa /Admin/Agency/Approve kullanır; bu adres eski formlar için kalır ve oraya döner.
    [HttpPost("Approvals/Approve")]
    [RequirePermission("reservations.edit")]
    [RequireModule(ModuleKeys.Agency)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ApproveAgencyRequest(int id, string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return BadRequest();
        var approvals = HttpContext?.RequestServices?.GetService<IDashboardApprovalService>();
        if (approvals == null) return NotFound();
        var (success, error) = await approvals.ApproveAgencyRequestAsync(id, version);
        if (success) TempData["SuccessMessage"] = "Acente talebi onaylandı.";
        else TempData["ErrorMessage"] = error;
        return Redirect(success ? "/Admin/Agency" : "/Admin/Agency?highlight=" + id);
    }

    [HttpGet("Edit/{id}")]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> Edit(int id, string? returnUrl = null)
    {
        var dto = await _reservationService.GetForEditAsync(id);
        if (dto == null) return NotFound();
        // Listeden gelen filtreli liste adresi; kaydettikten sonra oraya dönülür.
        ViewBag.ReturnUrl = SafeReturnUrl(returnUrl);

        await PopulateEditDropdowns(dto.Status == ReservationStatus.CheckedOut ? ReservationStatus.CheckedOut : null, dto.Source, dto.PaymentMethod);
        return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
    }

    [HttpPost("Edit/{id}")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> Edit(int id, ReservationEditDto dto, bool confirmStayRules = false, string? returnUrl = null)
    {
        var safeReturnUrl = SafeReturnUrl(returnUrl);
        ViewBag.ReturnUrl = safeReturnUrl; // doğrulama hatasında forma geri taşınsın

        if (id != dto.Id) return BadRequest();

        await ValidateChildCountAsync(dto.ChildCount);
        var existing = await _reservationService.GetForEditAsync(id);
        // Değişmeyen kaynak/ödeme yöntemi pasif ya da tanımı silinmiş olsa da kabul edilir (Heritage).
        await ValidateLookupsAsync(dto.Source, dto.PaymentMethod, existing?.Source, existing?.PaymentMethod);
        ValidateStayDates(dto);
        Task PopulateAsync(ReservationStatus? locked) => PopulateEditDropdowns(locked, existing?.Source, existing?.PaymentMethod);

        if (!ModelState.IsValid)
        {
            await PopulateAsync(dto.Status == ReservationStatus.CheckedOut ? ReservationStatus.CheckedOut : null);
            return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
        }

        if (existing != null)
            await ValidateChildAgesAsync(dto.ChildAges, dto.ChildCount,
                allowMissing: existing.ChildCount == dto.ChildCount && existing.ChildAges is not { Count: > 0 });
        if (!ModelState.IsValid)
        {
            await PopulateAsync(dto.Status == ReservationStatus.CheckedOut ? ReservationStatus.CheckedOut : null);
            return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
        }
        var oldStatus = existing?.Status.ToString() ?? "";

        if (existing?.Status == ReservationStatus.CheckedOut && dto.Status != ReservationStatus.CheckedOut)
        {
            ModelState.AddModelError(nameof(dto.Status), "Çıkış yapıldı statüsündeki rezervasyonların durumu değiştirilemez.");
            await PopulateAsync(existing.Status);
            return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
        }

        // Kalış kuralı yalnız oda/tarih değiştiyse sorulur (değişmeyen konaklama sonradan konan kuralla engellenmez).
        if (existing != null && (existing.RoomId != dto.RoomId || existing.CheckInDate.Date != dto.CheckInDate.Date
                || existing.CheckOutDate.Date != dto.CheckOutDate.Date)
            && await StayRuleGateAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate, confirmStayRules))
        {
            await PopulateAsync(dto.Status == ReservationStatus.CheckedOut ? ReservationStatus.CheckedOut : null);
            return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
        }

        dto.IsAdminOverride = true;
        var (success, error) = await _reservationService.UpdateReservationAsync(dto);

        if (!success)
        {
            ModelState.AddModelError(string.Empty, error!);
            await PopulateAsync(dto.Status == ReservationStatus.CheckedOut ? ReservationStatus.CheckedOut : null);
            return View("~/Views/Admin/Reservations/Edit.cshtml", dto);
        }

        // ===== DURUM DEĞİŞTİYSE E-POSTA =====
        if (oldStatus != dto.Status.ToString()
            && oldStatus != nameof(ReservationStatus.NoShow) && dto.Status != ReservationStatus.NoShow)
        {
            try
            {
                // Admin panelden → misafirin dilini bilmiyoruz, null geçiyoruz → varsayılan dil
                await _notificationService.NotifyStatusChangedAsync(id, oldStatus, dto.Status.ToString());
            }
            catch (Exception)
            {
                Serilog.Log.Error("Reservation notification failed.");
            }
        }

        // Heritage: "Giriş/Çıkış Yapıldı"ya geçildiyse konaklayanlar için otomatik KBS bildirimi.
        var kbsNote = await KbsAutoNotify.AfterStatusChangeAsync(HttpContext, id, existing?.Status, dto.Status);
        TempData["SuccessMessage"] = $"Rezervasyon {await ReservationCodeAsync(id)} güncellendi." + kbsNote;
        // Filtreli listeye geri dön (returnUrl) — yoksa düz listeye. Liste ise güncellenen satıra iner (#res-{id}).
        return Redirect(WithRowFragment(safeReturnUrl, id));
    }

    /// <summary>
    /// Heritage: konaklama kalış kuralına (en az gece, giriş/çıkış kapalı gün) uymuyorsa ve yetkili onaylamadıysa uyarıyı forma
    /// koyar ve true döner (kayıt yapılmaz). Form uyarıyla "Kurala rağmen kaydet" kutusunu gösterir (_StayRuleConfirm).
    /// </summary>
    private async Task<bool> StayRuleGateAsync(int roomId, DateTime checkIn, DateTime checkOut, bool confirmed)
    {
        if (confirmed || roomId <= 0 || checkOut <= checkIn) return false;
        var stayRules = HttpContext?.RequestServices?.GetService<IStayRuleService>();
        if (stayRules == null || await stayRules.PanelWarningAsync(roomId, checkIn, checkOut) is not { } warning) return false;
        ViewBag.StayRuleWarning = warning;
        return true;
    }

    [HttpGet("Create")]
    [RequirePermission("reservations.create")]
    public async Task<IActionResult> Create(int? roomId, DateTime? checkIn, DateTime? checkOut, string? returnUrl = null)
    {
        // Listeden açıldıysa filtreli liste adresi; kayıttan sonra oraya (yeni satıra) dönülür.
        ViewBag.ReturnUrl = SafeReturnUrl(returnUrl);
        await PopulateCreateDropdowns();
        // Tek birimli otelde (ana durum) o birim seçili gelir; takvimden gelen roomId her zaman seçilir.
        var activeRooms = (List<RoomListDto>)ViewBag.ActiveRooms;
        var dto = new ReservationEditDto
        {
            RoomId = roomId ?? (activeRooms.Count == 1 ? activeRooms[0].Id : 0),
            CheckInDate = checkIn ?? DateTime.Today,
            CheckOutDate = checkOut ?? DateTime.Today.AddDays(1),
            GuestCount = 2,
            Source = roomId.HasValue ? ReservationSources.Booking : ReservationSources.Direct,
            PaymentMethod = PaymentMethods.Cash,
            Status = ReservationStatus.Confirmed,
            Currency = "TL"
        };
        return View("~/Views/Admin/Reservations/Create.cshtml", dto);
    }

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequirePermission("reservations.create")]
    public async Task<IActionResult> Create(ReservationEditDto dto, bool confirmStayRules = false, string? returnUrl = null,
        [Bind(Prefix = ExtraRoomsPrefix)] List<ReservationCreateRoomInput>? extraRooms = null)
    {
        var safeReturnUrl = SafeReturnUrl(returnUrl);
        ViewBag.ReturnUrl = safeReturnUrl; // doğrulama hatasında forma geri taşınsın
        // Çok odalı: ilk kart eski alanlarla, diğerleri ExtraRooms[i] ile gelir; hata olursa bütün kartlar geri çizilir.
        extraRooms ??= new List<ReservationCreateRoomInput>();
        ViewBag.ExtraRooms = extraRooms;
        if (dto.Status == ReservationStatus.NoShow)
            ModelState.AddModelError(nameof(dto.Status), "Yeni rezervasyon Gelmedi durumunda oluşturulamaz.");
        await ValidateChildCountAsync(dto.ChildCount);
        await ValidateChildAgesAsync(dto.ChildAges, dto.ChildCount);
        await ValidateLookupsAsync(dto.Source, dto.PaymentMethod);
        ValidateStayDates(dto);

        if (dto.RatePlanId.HasValue)
        {
            if (dto.RatePlanId <= 0 || _ratePlans == null || await _ratePlans.FindActiveAsync(dto.RatePlanId.Value) == null)
                ModelState.AddModelError(nameof(dto.RatePlanId), "Seçilen fiyat planı artık sunulmuyor. Lütfen yeniden seçin.");
            if (dto.Currency != "TL")
                ModelState.AddModelError(nameof(dto.RatePlanId), "Fiyat planları TL tarifesini kullanır. Başka para biriminde tutarı elle girin ve Standart seçin.");
        }

        // Kart yoksa form RoomId göndermez (0): alanın altında açık mesaj.
        if (dto.RoomId <= 0 && ModelState.GetFieldValidationState(nameof(dto.RoomId)) != Microsoft.AspNetCore.Mvc.ModelBinding.ModelValidationState.Invalid)
            ModelState.AddModelError(nameof(dto.RoomId), "Oda seçimi zorunludur.");

        if (extraRooms.Count > 0)
            return await CreateGroupAsync(dto, extraRooms, confirmStayRules, safeReturnUrl);

        if (!ModelState.IsValid || await StayRuleGateAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate, confirmStayRules))
        {
            await PopulateCreateDropdowns();
            return View("~/Views/Admin/Reservations/Create.cshtml", dto);
        }

        var createDto = new ReservationCreateDto
        {
            RoomId = dto.RoomId,
            CheckInDate = dto.CheckInDate,
            CheckOutDate = dto.CheckOutDate,
            GuestName = dto.GuestName,
            GuestPhone = dto.GuestPhone,
            GuestEmail = dto.GuestEmail,
            GuestCount = dto.GuestCount,
            ChildCount = dto.ChildCount,
            ChildAges = dto.ChildAges,
            Source = dto.Source,
            PaymentMethod = dto.PaymentMethod,
            Notes = dto.Notes,
            RatePlanId = dto.RatePlanId,
            TotalPriceOverride = dto.TotalPrice,
            IsAdminOverride = true // Admin panelden geldiği için tarih çakışmalarını vs. göz ardı ediyoruz, yine de servis içinde kontrol var
        };

        var (createSuccess, createError, reservationId) = await _reservationService.CreateReservationAsync(createDto);

        if (!createSuccess)
        {
            ModelState.AddModelError(string.Empty, createError!);
            await PopulateCreateDropdowns();
            return View("~/Views/Admin/Reservations/Create.cshtml", dto);
        }

        if (reservationId.HasValue)
        {
            var updateDto = new ReservationEditDto
            {
                Id = reservationId.Value,
                RoomId = dto.RoomId,
                CheckInDate = dto.CheckInDate,
                CheckOutDate = dto.CheckOutDate,
                GuestName = dto.GuestName,
                GuestPhone = dto.GuestPhone,
                GuestEmail = dto.GuestEmail,
                GuestCount = dto.GuestCount,
                ChildCount = dto.ChildCount,
                ChildAges = dto.ChildAges,
                Source = dto.Source,
                PaymentMethod = dto.PaymentMethod,
                Status = dto.Status,
                Currency = dto.Currency,
                TotalPrice = dto.TotalPrice,
                PaidAmount = dto.PaidAmount,
                Notes = dto.Notes,
                IsAdminOverride = true
            };
            var (updated, updateError) = await _reservationService.UpdateReservationAsync(updateDto);
            if (!updated)
            {
                TempData["ErrorMessage"] = $"Rezervasyon oluşturuldu ancak ayrıntıları kaydedilemedi: {updateError} Lütfen düzenleme ekranından kontrol edin.";
                return RedirectToAction(nameof(Detail), new { id = reservationId.Value, returnUrl = safeReturnUrl });
            }

            // Heritage: formdaki "Alınan ön ödeme" tahsilat defterine ilk satır olarak yazılır.
            var collectError = await CollectInitialAsync(reservationId.Value, dto.PaidAmount, dto.PaymentMethod);
            if (collectError != null)
                TempData["ErrorMessage"] = $"Rezervasyon oluşturuldu, ancak ön ödeme kaydedilemedi: {collectError}";

            // ===== E-POSTA (admin'den → varsayılan dilde) =====
            try
            {
                await _notificationService.NotifyNewReservationAsync(reservationId.Value);
            }
            catch (Exception)
            {
                Serilog.Log.Error("Reservation notification failed.");
            }
        }

        if (reservationId is not int newId)
        {
            TempData["SuccessMessage"] = "Rezervasyon oluşturuldu.";
            return Redirect(safeReturnUrl);
        }
        TempData["SuccessMessage"] = $"Rezervasyon {await ReservationCodeAsync(newId)} oluşturuldu.";
        // Geldiği listeye (filtre, sıralama, sayfa) döner; liste ise yeni satıra iner (#res-{id}).
        return Redirect(WithRowFragment(safeReturnUrl, newId));
    }

    public const string ExtraRoomsPrefix = "ExtraRooms";

    /// <summary>
    /// 14.11.2026 çok odalı panel rezervasyonu: bütün odalar aynı tarih, misafir, ödeme yöntemi, plan, durum, kaynak ve notla
    /// tek seferde (hepsi ya da hiçbiri) kaydedilir — misafir sitesinin grup yolu (CreateBookingAsync: odalar sırayla kilitlenir,
    /// ortak misafir bağlantısı). Her odanın kendi tutarı vardır; alınan ön ödeme oda tutarlarına göre bölünür. Sonra tek odalı
    /// yoldaki gibi her kayda durum/para birimi/tutar yazılır, ön ödeme deftere girer ve misafire tek grup e-postası gider.
    /// </summary>
    private async Task<IActionResult> CreateGroupAsync(ReservationEditDto dto, List<ReservationCreateRoomInput> extraRooms,
        bool confirmStayRules, string safeReturnUrl)
    {
        var rooms = new List<(string Prefix, ReservationCreateRoomInput Input)>
        {
            ("", new ReservationCreateRoomInput { RoomId = dto.RoomId, GuestCount = dto.GuestCount, ChildCount = dto.ChildCount,
                ChildAges = dto.ChildAges, TotalPrice = dto.TotalPrice })
        };
        rooms.AddRange(extraRooms.Select((room, index) => ($"{ExtraRoomsPrefix}[{index}].", room)));

        // Oda yalnız bu otelin etkin odalarından seçilebilir (başka otelin oda numarası "bulunamadı" olur); aynı oda iki kez olmaz.
        var active = (await _roomService.GetAllActiveRoomsAsync()).ToDictionary(r => r.Id);
        var seen = new HashSet<int>();
        foreach (var (prefix, room) in rooms)
        {
            if (prefix.Length > 0)
            {
                await ValidateChildCountAsync(room.ChildCount, prefix + nameof(room.ChildCount));
                await ValidateChildAgesAsync(room.ChildAges, room.ChildCount, key: prefix + nameof(room.ChildAges));
            }
            if (room.RoomId <= 0 && prefix.Length == 0) continue; // "Oda seçimi zorunludur." yukarıda
            if (!active.TryGetValue(room.RoomId, out var info))
            {
                ModelState.AddModelError(prefix + nameof(room.RoomId), "Seçilen oda bulunamadı.");
                continue;
            }
            if (!seen.Add(room.RoomId))
            {
                ModelState.AddModelError(prefix + nameof(room.RoomId), $"{info.Name} zaten seçili; aynı oda iki kez eklenemez.");
                continue;
            }
            if (room.GuestCount > info.Capacity)
                ModelState.AddModelError(prefix + nameof(room.GuestCount), $"Bu oda maksimum {info.Capacity} kişiliktir.");
            if (room.ChildCount > info.MaxChildren)
                ModelState.AddModelError(prefix + nameof(room.ChildCount), info.MaxChildren == 0
                    ? "Bu odaya çocuk eklenemez." : $"Bu odaya en fazla {info.MaxChildren} çocuk eklenebilir.");
        }

        // Dolu oda kendi kartında yazılır; takvimde kapalı gün tek odalıdaki gibi panelden geçilebilir (IsAdminOverride).
        if (ModelState.IsValid)
            foreach (var (prefix, room) in rooms)
                if (!await _reservationService.IsRoomAvailableAsync(room.RoomId, dto.CheckInDate, dto.CheckOutDate)
                    && (await ConflictingStaysAsync(room.RoomId, dto.CheckInDate, dto.CheckOutDate)).Count > 0)
                    ModelState.AddModelError(prefix + nameof(room.RoomId), $"{active[room.RoomId].Name} bu tarihlerde dolu.");

        if (!ModelState.IsValid || await GroupStayRuleGateAsync(rooms.Select(r => r.Input.RoomId).ToList(),
                dto.CheckInDate, dto.CheckOutDate, confirmStayRules))
        {
            await PopulateCreateDropdowns();
            return View("~/Views/Admin/Reservations/Create.cshtml", dto);
        }

        var policyGuests = rooms.Sum(r => r.Input.GuestCount);
        var createDtos = rooms.Select(r => new ReservationCreateDto
        {
            RoomId = r.Input.RoomId,
            CheckInDate = dto.CheckInDate,
            CheckOutDate = dto.CheckOutDate,
            GuestName = dto.GuestName,
            GuestPhone = dto.GuestPhone,
            GuestEmail = dto.GuestEmail,
            GuestCount = r.Input.GuestCount,
            ChildCount = r.Input.ChildCount,
            ChildAges = r.Input.ChildAges,
            PolicyGuestCount = policyGuests, // grupta iptal koşulu grubun toplam kişisiyle (misafir sitesindeki gibi)
            Source = dto.Source,
            PaymentMethod = dto.PaymentMethod,
            Notes = dto.Notes,
            RatePlanId = dto.RatePlanId,
            TotalPriceOverride = r.Input.TotalPrice,
            IsAdminOverride = true
        }).ToList();

        var (code, createError, ids) = await _reservationService.CreateBookingAsync(createDtos);
        if (code != BookingQuoteCode.Ok || ids.Count != rooms.Count)
        {
            ModelState.AddModelError(string.Empty, createError ?? "Rezervasyon oluşturulamadı.");
            await PopulateCreateDropdowns();
            return View("~/Views/Admin/Reservations/Create.cshtml", dto);
        }

        var paidShares = SplitByTotals(dto.PaidAmount, rooms.Select(r => r.Input.TotalPrice).ToList());
        var problems = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            var room = rooms[i].Input;
            var (updated, updateError) = await _reservationService.UpdateReservationAsync(new ReservationEditDto
            {
                Id = ids[i],
                RoomId = room.RoomId,
                CheckInDate = dto.CheckInDate,
                CheckOutDate = dto.CheckOutDate,
                GuestName = dto.GuestName,
                GuestPhone = dto.GuestPhone,
                GuestEmail = dto.GuestEmail,
                GuestCount = room.GuestCount,
                ChildCount = room.ChildCount,
                ChildAges = room.ChildAges,
                Source = dto.Source,
                PaymentMethod = dto.PaymentMethod,
                Status = dto.Status,
                Currency = dto.Currency,
                TotalPrice = room.TotalPrice,
                PaidAmount = paidShares[i],
                Notes = dto.Notes,
                IsAdminOverride = true
            });
            if (!updated)
            {
                problems.Add($"{active[room.RoomId].Name}: ayrıntılar kaydedilemedi ({updateError})");
                continue;
            }
            if (await CollectInitialAsync(ids[i], paidShares[i], dto.PaymentMethod) is { } collectError)
                problems.Add($"{active[room.RoomId].Name}: ön ödeme kaydedilemedi ({collectError})");
        }

        // ===== TEK GRUP E-POSTASI (admin'den → varsayılan dilde) =====
        try
        {
            await _notificationService.NotifyGroupReservationAsync(ids.ToList());
        }
        catch (Exception)
        {
            Serilog.Log.Error("Reservation notification failed.");
        }

        var settings = await _settingService.GetAllAsync();
        var prefixSetting = settings.TryGetValue(ReservationCode.SettingKey, out var codePrefix) ? codePrefix : ReservationCode.DefaultPrefix;
        var codes = string.Join(", ", ids.Select(id => ReservationCode.Format(prefixSetting, id)));
        if (problems.Count > 0)
        {
            TempData["ErrorMessage"] = $"{ids.Count} odalı rezervasyon oluşturuldu ({codes}), ancak: {string.Join("; ", problems)}. Lütfen detaydan kontrol edin.";
            return RedirectToAction(nameof(Detail), new { id = ids[0], returnUrl = safeReturnUrl });
        }
        TempData["SuccessMessage"] = $"{ids.Count} odalı rezervasyon oluşturuldu: {codes}";
        // Geldiği listeye döner; liste ise grubun ilk satırına iner.
        return Redirect(WithRowFragment(safeReturnUrl, ids[0]));
    }

    /// <summary>Kalış kuralı grupta her oda için sorulur; uyarılar (oda adıyla) tek kutuda yazılır, tek onay bütün grubu kapsar.</summary>
    private async Task<bool> GroupStayRuleGateAsync(IReadOnlyList<int> roomIds, DateTime checkIn, DateTime checkOut, bool confirmed)
    {
        if (confirmed || checkOut <= checkIn) return false;
        var stayRules = HttpContext?.RequestServices?.GetService<IStayRuleService>();
        if (stayRules == null) return false;
        var warnings = new List<string>();
        foreach (var roomId in roomIds)
            if (await stayRules.PanelWarningAsync(roomId, checkIn, checkOut) is { } warning)
                warnings.Add(warning);
        if (warnings.Count == 0) return false;
        ViewBag.StayRuleWarning = string.Join(" ", warnings);
        return true;
    }

    /// <summary>
    /// Alınan ön ödemeyi oda tutarlarıyla orantılı böler (kuruşa yuvarlanır, artan son odaya); toplam girilen tutara tam eşittir.
    /// Bütün tutarlar sıfırsa eşit bölünür.
    /// </summary>
    public static IReadOnlyList<decimal> SplitByTotals(decimal amount, IReadOnlyList<decimal> totals)
    {
        if (totals.Count == 0) return Array.Empty<decimal>();
        var shares = new decimal[totals.Count];
        if (amount <= 0) return shares;
        var weights = totals.Select(t => Math.Max(0, t)).ToList();
        var sum = weights.Sum();
        if (sum <= 0) weights = totals.Select(_ => 1m).ToList();
        sum = weights.Sum();
        decimal given = 0;
        for (var i = 0; i < totals.Count - 1; i++)
        {
            shares[i] = Math.Round(amount * weights[i] / sum, 2, MidpointRounding.AwayFromZero);
            given += shares[i];
        }
        shares[^1] = amount - given;
        return shares;
    }

    /// <summary>
    /// 14.11.2026 Yeni Rezervasyon "Odalar": seçilen tarihlerde her etkin odanın durumu — ok (müsait), full (çakışan kayıt; eklenemez),
    /// closed (yalnız takvimde kapalı gün; panelden eklenebilir). Misafir bilgisi dönmez.
    /// </summary>
    [HttpGet("RoomAvailability")]
    [RequirePermission("reservations.view")]
    public async Task<IActionResult> RoomAvailability(DateTime checkIn, DateTime checkOut)
    {
        if (!ModelState.IsValid || checkIn == default || checkOut == default || checkIn >= checkOut
            || checkIn.TimeOfDay != TimeSpan.Zero || checkOut.TimeOfDay != TimeSpan.Zero)
            return Json(new { success = false });
        var rooms = new List<object>();
        foreach (var room in await _roomService.GetAllActiveRoomsAsync())
        {
            var state = "ok";
            if (!await _reservationService.IsRoomAvailableAsync(room.Id, checkIn, checkOut))
                state = (await ConflictingStaysAsync(room.Id, checkIn, checkOut)).Count > 0 ? "full" : "closed";
            rooms.Add(new { id = room.Id, state });
        }
        return Json(new { success = true, rooms });
    }

    // Ters tarih alan altında gösterilir (Çıkış Tarihi); servis yine kendi denetimini yapar.
    public const string CheckOutBeforeCheckInMessage = "Çıkış tarihi girişten sonra olmalı.";

    private void ValidateStayDates(ReservationEditDto dto)
    {
        if (dto.CheckInDate != default && dto.CheckOutDate != default && dto.CheckOutDate.Date <= dto.CheckInDate.Date
            && ModelState.GetFieldValidationState(nameof(dto.CheckOutDate)) != Microsoft.AspNetCore.Mvc.ModelBinding.ModelValidationState.Invalid)
            ModelState.AddModelError(nameof(dto.CheckOutDate), CheckOutBeforeCheckInMessage);
    }

    // Listede satırın kimliği (_ReservationListPartial: id="res-{id}"); kayıttan sonra liste o satıra iner.
    public static string ListRowId(int id) => "res-" + id;

    public static string WithRowFragment(string url, int id)
    {
        if (url.Contains('#')) return url;
        var path = url.Split('?', 2)[0].TrimEnd('/');
        return string.Equals(path, "/Admin/ReservationManagement", StringComparison.OrdinalIgnoreCase) ? url + "#" + ListRowId(id) : url;
    }

    private async Task<string> ReservationCodeAsync(int id)
    {
        var settings = await _settingService.GetAllAsync();
        var prefix = settings.TryGetValue(IVA.HotelManagement.Core.Helpers.ReservationCode.SettingKey, out var codePrefix)
            ? codePrefix : IVA.HotelManagement.Core.Helpers.ReservationCode.DefaultPrefix;
        return IVA.HotelManagement.Core.Helpers.ReservationCode.Format(prefix, id);
    }

    [HttpGet("CalculatePrice")]
    [RequirePermission("reservations.view")]
    public async Task<IActionResult> CalculatePrice(int roomId, DateTime checkIn, DateTime checkOut,
        int guestCount = 1, List<int>? childAges = null, int? ratePlanId = null, string currency = "TL")
    {
        // Eksik/biçimsiz tarih ile ters tarih ayrı yazılır; ters tarih metni form alanının altındakiyle aynıdır.
        if (!ModelState.IsValid || checkIn == default || checkOut == default
            || checkIn.TimeOfDay != TimeSpan.Zero || checkOut.TimeOfDay != TimeSpan.Zero)
            return Json(new { success = false, message = "Geçersiz tarih." });
        if (checkIn >= checkOut)
            return Json(new { success = false, message = CheckOutBeforeCheckInMessage });

        if (currency != "TL")
            return Json(new { success = false, message = PanelPriceCurrencyReason });

        ActiveRatePlan? plan = null;
        if (ratePlanId.HasValue)
        {
            plan = ratePlanId <= 0 || _ratePlans == null ? null : await _ratePlans.FindActiveAsync(ratePlanId.Value);
            if (plan == null)
                return Json(new { success = false, message = "Seçilen fiyat planı artık sunulmuyor. Lütfen yeniden seçin." });
        }

        var (quote, error) = await CalculatePanelPriceAsync(roomId, checkIn, checkOut, guestCount, childAges, plan);
        if (quote == null) return Json(new { success = false, message = error });
        return Json(new { success = true, nights = quote.Nights, totalPrice = quote.TotalPrice,
            roomPrice = quote.RoomPrice, childFee = quote.ChildFee, avgPerNight = quote.Average,
            available = quote.Available, conflicts = quote.Conflicts,
            ratePlanId = plan?.Id, ratePlanName = plan?.Name, nonRefundable = plan?.NonRefundable ?? false,
            boardName = quote.BoardName, currency = "TL" });
    }

    /// <summary>
    /// 14.11.2026 Yeni Rezervasyon: oda doluysa çakışan kayıtların tarihleri ("12.11–15.11") formda yazılır. Yalnız tarih döner;
    /// liste sorgusu (oda + girişi seçilen çıkıştan önce, iptal hariç) kullanılır, çakışma kuralı HasConflictAsync ile aynıdır
    /// (Gelmedi odayı tutmaz). Boş liste: oda takvimde kapalı gün yüzünden dolu görünür.
    /// </summary>
    private async Task<List<object>> ConflictingStaysAsync(int roomId, DateTime checkIn, DateTime checkOut, int? excludeReservationId = null)
    {
        var page = await _reservationService.GetFilteredReservationsAsync(new ReservationFilterDto
        {
            RoomId = roomId, ExcludeCancelled = true, DateTo = checkOut.AddDays(-1),
            SortBy = "CheckInDate", SortDir = "desc", Page = 1, PageSize = 10
        });
        return (page?.Items ?? [])
            .Where(r => r.Id != excludeReservationId && r.CheckOutDate.Date > checkIn && r.StatusRaw != nameof(ReservationStatus.NoShow)
                && r.StatusRaw != nameof(ReservationStatus.Cancelled))
            .OrderBy(r => r.CheckInDate).Take(3)
            .Select(r => (object)new { checkIn = r.CheckInDate.ToString("yyyy-MM-dd"), checkOut = r.CheckOutDate.ToString("yyyy-MM-dd") })
            .ToList();
    }

    [HttpPost("UpdateStatus")]
    [RequirePermission("reservations.edit", StaffAccess.ReservationStatusPermission)]
    [ValidateAntiForgeryToken]
    [StaffAllowed]
    public async Task<IActionResult> UpdateStatus(int id, ReservationStatus newStatus,
        bool refundCardPayments = false, bool cancelWholeGroup = false)
    {
        bool isAjax = AjaxRequest.IsLegacyAjax(Request);
        if (newStatus == ReservationStatus.Cancelled && (refundCardPayments || cancelWholeGroup))
        {
            if (StaffAccess.IsStaffOnly(User)) return Forbid();
            if (refundCardPayments && !await CanAsync("payments.refund")) return Forbid();
            if (cancelWholeGroup) return await CancelWholeGroupAsync(id, refundCardPayments, isAjax);
        }
        // Staff may only check guests in/out; approving or cancelling stays with Admin/Manager.
        if (StaffAccess.IsStaffOnly(User) && !StaffAccess.Statuses.Contains(newStatus))
        {
            const string denied = "Bu durum değişikliği için yetkiniz yok; personel yalnız giriş/çıkış yapabilir.";
            if (isAjax) return Json(new { success = false, message = denied });
            TempData["ErrorMessage"] = denied;
            return RedirectToAction(nameof(Index));
        }

        var existing = await _reservationService.GetForEditAsync(id);
        var oldStatus = existing?.Status.ToString() ?? "";

        // The service checks source -> target on the current record (Staff: check-in/out of confirmed stays only).
        var (success, error) = await _reservationService.UpdateStatusAsync(id, newStatus, StaffAccess.Actor(User));


        if (!success)
        {
            if (isAjax) return Json(new { success = false, message = error });
            TempData["ErrorMessage"] = error;
        }
        else
        {
            string refundNote = "";
            if (newStatus == ReservationStatus.Cancelled && refundCardPayments)
            {
                var (refunded, refundError, total) = await _paymentManagementService.RefundAllForReservationAsync(
                    id, HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1", actor: User.Identity?.Name);
                if (total > 0) refundNote = $" Kart ödemesi iade edildi (₺{MoneyFormat.N2(total)}).";
                if (!refunded) refundNote += $" UYARI: İade tamamlanmadı — {refundError}";
            }
            // Takvimin günlük durum listesi (CalendarController.UpdateDailyStatus) aynı bildirim yolunu kullanır.
            await ReservationStatusNotify.AfterStatusChangeAsync(_notificationService, id, oldStatus, newStatus);

            var kbsNote = await KbsAutoNotify.AfterStatusChangeAsync(HttpContext, id, existing?.Status, newStatus);
            if (isAjax) return Json(new { success = true, kbsNote, refundNote });
            TempData["SuccessMessage"] = StatusChangedMessage(newStatus, oldStatus) + kbsNote + refundNote;
        }

        // Filtrelerle birlikte aynı sayfaya geri dön
        var referer = Request.Headers["Referer"].ToString();
        if (!string.IsNullOrEmpty(referer))
            return Redirect(referer);

        return RedirectToAction(nameof(Index));
    }

    // Durum değişikliğinin sonucu açıkça yazılır ("Durum güncellendi" yerine).
    public static string StatusChangedMessage(ReservationStatus newStatus, string? oldStatus) => newStatus switch
    {
        ReservationStatus.Cancelled => "Rezervasyon iptal edildi.",
        ReservationStatus.CheckedIn => "Misafirin girişi yapıldı.",
        ReservationStatus.CheckedOut => "Misafirin çıkışı yapıldı.",
        ReservationStatus.NoShow => "Rezervasyon Gelmedi olarak işaretlendi; oda geceleri satışa açıldı.",
        ReservationStatus.Confirmed when oldStatus == nameof(ReservationStatus.NoShow) => "Gelmedi işareti geri alındı; rezervasyon onaylı.",
        ReservationStatus.Confirmed => "Rezervasyon onaylandı.",
        ReservationStatus.Pending => "Rezervasyon beklemeye alındı.",
        _ => "Rezervasyon durumu güncellendi."
    };

    private async Task<IActionResult> CancelWholeGroupAsync(int id, bool refundCardPayments, bool isAjax)
    {
        IActionResult Done(bool success, string message)
        {
            if (isAjax) return Json(new { success, message, refundNote = success ? " " + message : "" });
            TempData[success ? "SuccessMessage" : "ErrorMessage"] = message;
            var referer = Request.Headers["Referer"].ToString();
            return !string.IsNullOrEmpty(referer) && Url.IsLocalUrl(referer)
                ? Redirect(referer) : RedirectToAction(nameof(Detail), new { id });
        }

        var group = await _reservationService.GetGroupInfoAsync(id);
        if (!group.IsGroup) return Done(false, "Bu kayıt bir grup rezervasyonu değil.");
        if (group.OpenIds.Count == 0) return Done(false, "Grupta iptal edilecek açık oda yok.");
        var cancelled = new List<int>();
        var errors = new List<string>();
        foreach (var memberId in group.OpenIds)
        {
            var oldStatus = (await _reservationService.GetForEditAsync(memberId))?.Status.ToString() ?? "";
            var (ok, error) = await _reservationService.UpdateStatusAsync(memberId, ReservationStatus.Cancelled);
            if (!ok) { errors.Add($"#{memberId}: {error}"); continue; }
            cancelled.Add(memberId);
            try { await _notificationService.NotifyStatusChangedAsync(memberId, oldStatus, nameof(ReservationStatus.Cancelled)); }
            catch (Exception) { Serilog.Log.Error("Reservation notification failed."); }
        }
        if (cancelled.Count == 0) return Done(false, "Grup iptal edilemedi. " + string.Join(" ", errors));
        var message = $"Grubun {cancelled.Count} odası iptal edildi.";
        if (errors.Count > 0) message += " UYARI: iptal edilemeyen odalar — " + string.Join(" ", errors);
        if (refundCardPayments)
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
            var results = new List<(bool Success, string? ErrorMessage, decimal RefundedTotal)>();
            if (errors.Count == 0)
                results.Add(await _paymentManagementService.RefundAllForReservationAsync(id, ip, true, User.Identity?.Name));
            else
                foreach (var memberId in cancelled)
                    results.Add(await _paymentManagementService.RefundAllForReservationAsync(memberId, ip, actor: User.Identity?.Name));
            var total = results.Sum(r => r.RefundedTotal);
            if (total > 0) message += $" Kart ödemesi iade edildi (₺{MoneyFormat.N2(total)}).";
            var refundErrors = results.Where(r => !r.Success).Select(r => r.ErrorMessage).Where(s => !string.IsNullOrWhiteSpace(s));
            if (refundErrors.Any()) message += " UYARI: İade tamamlanmadı — " + string.Join(" | ", refundErrors);
        }
        return Done(true, message);
    }

    [HttpPost("SetInvoice")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetInvoice(int id, bool issued)
    {
        var (success, error) = await _reservationService.SetInvoiceIssuedAsync(id, issued);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success
            ? (issued ? "Fatura kesildi olarak işaretlendi." : "Fatura işareti kaldırıldı.")
            : error;
        return RedirectToAction(nameof(Detail), new { id });
    }

    [HttpPost("MarkAsPaid")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAsPaid(int id)
    {
        var (success, error) = await _reservationService.MarkAsPaidAsync(id, User.Identity?.Name);

        bool isAjax = AjaxRequest.IsLegacyAjax(Request);
        if (!success)
        {
            if (isAjax) return Json(new { success = false, message = error });
            TempData["ErrorMessage"] = error;
        }
        else
        {
            if (isAjax) return Json(new { success = true });
            TempData["SuccessMessage"] = "Rezervasyon ödemesi tamamlandı olarak işaretlendi.";
        }

        var referer = Request.Headers["Referer"].ToString();
        if (!string.IsNullOrEmpty(referer))
            return Redirect(referer);

        return RedirectToAction(nameof(Index));
    }

    // Heritage listesi "Kalıcı Sil": yalnız Admin, yalnız iptal edilmiş kayıt; takvimdeki QuickDelete gibi Booking/Airbnb
    // kaydı silinmez. Servis tahsilat kaydı olanı yine reddeder.
    [HttpPost("Delete")]
    [Authorize(Roles = "Admin")]
    [RequirePermission("reservations.delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id)
    {
        var existing = await _reservationService.GetForEditAsync(id);
        if (existing == null)
            TempData["ErrorMessage"] = "Rezervasyon bulunamadı.";
        else if (existing.Status != ReservationStatus.Cancelled)
            TempData["ErrorMessage"] = "Yalnız iptal edilmiş rezervasyon kalıcı olarak silinebilir.";
        else if (existing.Source is ReservationSources.Booking or ReservationSources.Airbnb)
            TempData["ErrorMessage"] = "Bu rezervasyon dış platformdan (Booking/Airbnb) geldiği için silinemez.";
        else
        {
            var (success, error) = await _reservationService.DeleteAsync(id);
            if (success) TempData["SuccessMessage"] = $"#{id} rezervasyonu kalıcı olarak silindi.";
            else TempData["ErrorMessage"] = error;
        }

        var referer = Request.Headers["Referer"].ToString();
        if (!string.IsNullOrEmpty(referer))
            return Redirect(referer);

        return RedirectToAction(nameof(Index));
    }

    /// <summary>Oluşturma formundaki ilk ödemeyi deftere yazar; tutar yoksa bir şey yapmaz. Hata metni ya da null.</summary>
    private async Task<string?> CollectInitialAsync(int reservationId, decimal amount, string method)
    {
        if (amount <= 0) return null;
        var ledger = HttpContext?.RequestServices?.GetService<IPaymentLedgerService>();
        if (ledger == null) return "Tahsilat defteri kullanılamıyor.";
        var (ok, error) = await ledger.CollectAsync(reservationId, amount, method, DateTime.Today, "Alınan ön ödeme", User.Identity?.Name);
        return ok ? null : error;
    }

    [HttpGet("TodayActions/{id:int}")]
    [StaffAllowed]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> TodayActions(int id, string? returnUrl = null)
    {
        if (!StaffAccess.IsStaffOnly(User) && !await CanAsync("reservations.view")) return StatusCode(403);
        var reservation = await _reservationService.GetConfirmationAsync(id);
        if (reservation == null) return NotFound();
        ViewBag.ReturnUrl = SafeReturnUrl(returnUrl);
        ViewBag.TodayVersion = (await _reservationService.GetForEditAsync(id))?.Version;
        ViewBag.TodayCanStatus = StaffAccess.IsStaffOnly(User) || await CanAsync("reservations.edit");
        ViewBag.TodayCanEdit = await CanAsync("reservations.edit");
        // The existing daily KBS board owns eligibility; do not offer an anchor that has no card.
        ViewBag.TodayCanKbs = await CanAsync("reservations.view")
            && (await GuestService.GetDailyAsync(IVA.HotelManagement.Web.Helpers.HotelClock.Today(HttpContext))).Any(r => r.Id == id);
        ViewBag.TodayLedger = await CanAsync("reservations.edit")
            ? await HttpContext.RequestServices.GetRequiredService<IPaymentLedgerService>().GetAsync(id) : null;
        var guests = await GuestService.GetByReservationAsync(id);
        ViewBag.TodayKbs = guests.Count == 0 ? "Konaklayan kimliği henüz eklenmedi."
            : $"{guests.Count} konaklayan · giriş bildirimi {guests.Count(g => g.KbsEntryAt != null)} · çıkış bildirimi {guests.Count(g => g.KbsExitAt != null)} · bildirim hatası {guests.Count(g => g.LastKbsSuccess == false)}";
        return PartialView("~/Views/Admin/Dashboard/_TodayActions.cshtml", reservation);
    }

    [HttpPost("TodayStatus")]
    [StaffAllowed]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TodayStatus(int id, ReservationStatus newStatus)
    {
        if (!StaffAccess.IsStaffOnly(User) && !await CanAsync("reservations.edit")) return StatusCode(403);
        if (StaffAccess.IsStaffOnly(User) && !StaffAccess.Statuses.Contains(newStatus)) return StatusCode(403);
        if (await _reservationService.GetForEditAsync(id) == null) return NotFound();
        return await UpdateStatus(id, newStatus);
    }

    [HttpPost("TodayCollect")]
    [StaffAllowed]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TodayCollect(int reservationId, string? amountText, string? method,
        DateTime? date, string? note, long? version)
    {
        if (!await CanAsync("reservations.edit")) return StatusCode(403);
        if (await _reservationService.GetForEditAsync(reservationId) == null) return NotFound();
        if (version == null) return BadRequest(new { success = false, message = "Formu yeniden açın." });
        return await CollectPayment(reservationId, amountText, method, date, note, version, true);
    }

    // Heritage tahsilat defteri: panelden tahsilat al / geri al (reservations.edit).
    [HttpPost("CollectPayment")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CollectPayment(int reservationId, string? amountText, string? method, DateTime? date, string? note, long? version = null, bool todayQuick = false)
    {
        var ledger = HttpContext?.RequestServices?.GetService<IPaymentLedgerService>();
        if (ledger == null) return NotFound();
        bool ok = false;
        string? error = "Tutar geçerli değil. Örnek format: 1.250,00";
        if (TryParseMoney(amountText, out var amount))
        {
            (ok, error) = version is { } expected
                ? await ledger.CollectAsync(reservationId, amount, method, date, note, User.Identity?.Name, expected)
                : await ledger.CollectAsync(reservationId, amount, method, date, note, User.Identity?.Name);
        }
        var message = ok ? $"Tahsilat kaydedildi: ₺{MoneyFormat.N2(amount)}" : error;
        if (todayQuick) return Json(new { success = ok, message });
        TempData[ok ? "SuccessMessage" : "ErrorMessage"] = message;
        return Redirect(Url.Action(nameof(Detail), new { id = reservationId }) + "#paymentLedger");
    }

    [HttpPost("ReversePaymentEntry")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReversePaymentEntry(int entryId)
    {
        var ledger = HttpContext?.RequestServices?.GetService<IPaymentLedgerService>();
        if (ledger == null) return NotFound();
        var (ok, error, reservationId) = await ledger.ReverseAsync(entryId, User.Identity?.Name);
        if (reservationId == 0)
        {
            TempData["ErrorMessage"] = error;
            return RedirectToAction(nameof(Index));
        }
        if (ok) TempData["SuccessMessage"] = "Tahsilat geri alındı.";
        else TempData["ErrorMessage"] = error;
        return Redirect(Url.Action(nameof(Detail), new { id = reservationId }) + "#paymentLedger");
    }

    [HttpGet("Detail/{id}")]
    [RequirePermission("reservations.view")]
    [StaffAllowed]
    public async Task<IActionResult> Detail(int id, string? returnUrl = null)
    {
        var confirmation = await _reservationService.GetConfirmationAsync(id);
        if (confirmation == null) return NotFound();

        // "Listeye Dön" filtreleri koruyarak dönebilsin (yalnız yerel adres).
        ViewBag.ReturnUrl = SafeReturnUrl(returnUrl);

        var settings = await _settingService.GetAllAsync();
        ViewBag.ReservationCodePrefix = settings.TryGetValue(IVA.HotelManagement.Core.Helpers.ReservationCode.SettingKey, out var codePrefix)
            ? codePrefix : IVA.HotelManagement.Core.Helpers.ReservationCode.DefaultPrefix;
        // WhatsApp PDF bağlantısı platformdaki otel adresiyle (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); yoksa görünüm istek adresine düşer.
        ViewBag.SiteBaseUrl = HttpContext?.RequestServices?.GetService<ITenantSiteAddress>() is { } siteAddress
            ? await siteAddress.GetBaseUrlAsync(HttpContext.RequestAborted) : null;
        ViewBag.OnlinePaymentEnabled = HttpContext?.RequestServices?.GetService<IOnlinePaymentAvailability>() is { } onlinePayment
            && await onlinePayment.IsAvailableAsync();
        ViewBag.UsdPaymentReady = decimal.TryParse(settings.GetValueOrDefault("exchange_rate_usd"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var usdRate) && usdRate > 0.000001m && usdRate <= 100m;
        ViewBag.EurPaymentReady = decimal.TryParse(settings.GetValueOrDefault("exchange_rate_eur"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var eurRate) && eurRate > 0.000001m && eurRate <= 100m;
        // PDF düğmeleri PDF modülüne bağlı (tasarım T2b'deki onay sayfasıyla aynı kural).
        ViewBag.PdfConfirmationEnabled = HttpContext?.RequestServices?.GetService<IModuleService>() is { } modules
            && await modules.IsEnabledAsync(ModuleKeys.PdfConfirmation);
        ViewBag.Payments = await _paymentManagementService.GetPaymentsAsync(id);
        ViewBag.GroupInfo = await _reservationService.GetGroupInfoAsync(id);
        // B4: ön ödemenin altında kısmi ödeme alınmış beklemedeki rezervasyon (grupta odaların toplamı).
        var depositRooms = confirmation.GroupKey != null
            ? (await _reservationService.GetGroupConfirmationsAsync(confirmation.GroupKey)).ToList()
            : [confirmation];
        if (depositRooms.Count == 0) depositRooms = [confirmation];
        ViewBag.DepositPaid = depositRooms.Sum(c => c.PaidAmount);
        var depositRows = depositRooms
            .Select(c => new IVA.HotelManagement.Core.Helpers.PrepaymentDeposit.Row(c.StatusRaw == "Pending", c.PaidAmount, c.TotalPrice, c.PrepaymentAmount))
            .ToList();
        ViewBag.DepositShortfall = IVA.HotelManagement.Core.Helpers.PrepaymentDeposit.Shortfall(depositRows);
        // Ödeme Linki kartında "Ön ödeme" seçeneği yalnız koşul uygunsa (beklemede, ön ödeme > 0 ve kalandan küçük).
        ViewBag.DepositLinkAmount = IVA.HotelManagement.Core.Helpers.PrepaymentDeposit.For(depositRows);
        ViewBag.RefundHistory = await _paymentManagementService.GetRefundHistoryAsync(id);
        ViewBag.PaymentLedger = HttpContext?.RequestServices?.GetService<IPaymentLedgerService>() is { } ledger
            ? await ledger.GetAsync(id) : null;
        ViewBag.History = HttpContext?.RequestServices?.GetService<IReservationHistoryService>() is { } history
            ? await history.GetAsync(id) : null;
        // Tahsilat al / geri al: RequirePermission("reservations.edit") ile aynı kural (personel hariç).
        ViewBag.CanEditPayments = User.IsInRole("Admin")
            || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", "reservations.edit"));
        ViewBag.CanRefundPayments = User.IsInRole("Admin")
            || (User.IsInRole("Manager") && await _permissionService.HasPermissionAsync("Manager", "payments.refund"));
        // Misafir rozetleri (eski misafir, kara liste) herkese; misafir kartı (diğer konaklamalar, not, kara liste formu)
        // yalnız yönetici/müdüre — ön büro misafir geçmişini ve notları görmez (Heritage Faz 6.8b + SaaS kuralı).
        if (HttpContext?.RequestServices?.GetService<IGuestProfileService>() is { } guests)
        {
            ViewBag.GuestBadge = (await guests.BadgesAsync([id])).GetValueOrDefault(id);
            if (!StaffAccess.IsStaffOnly(User))
                ViewBag.GuestProfile = await guests.GetByReservationAsync(id);
        }

        return View("~/Views/Admin/Reservations/Detail.cshtml", confirmation);
    }

    // Panelden misafire ödeme bağlantısı: kalanın tamamı ya da ön ödeme (ürün kararı 04.11.2026, B4: özel tutar yok).
    [HttpPost("PaymentLinkToken")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> PaymentLinkToken(int reservationId, string currency = "TRY", string mode = "full")
    {
        currency = string.IsNullOrWhiteSpace(currency) ? "TRY" : currency.Trim().ToUpperInvariant();
        if (currency is not ("TRY" or "USD" or "EUR"))
            return BadRequest(new { error = "Geçersiz para birimi." });
        if (mode == "custom")
            return BadRequest(new { error = "Özel tutarlı bağlantı kaldırıldı: online ödeme yalnız ön ödeme ya da kalanın tamamı ile alınır." });
        if (mode is not ("full" or "deposit"))
            return BadRequest(new { error = "Geçersiz ödeme türü." });

        var tenant = HttpContext.RequestServices.GetService<ITenantContext>();
        var protection = HttpContext.RequestServices.GetService<IDataProtectionProvider>();
        if (tenant?.IsResolved != true || protection == null)
            return NotFound();
        if (HttpContext.RequestServices.GetService<IOnlinePaymentAvailability>() is not { } onlinePayment
            || !await onlinePayment.IsAvailableAsync())
            return BadRequest(new { error = "Online ödeme bu otelde açık değil." });
        var quote = await _paymentManagementService.QuotePaymentAsync(reservationId, mode, null, currency);
        if (!quote.Success)
            return BadRequest(new { error = quote.ErrorMessage ?? "Bu rezervasyon ödemeye açık değil." });
        var guestToken = await _reservationService.GetGuestAccessTokenAsync(reservationId);
        if (string.IsNullOrEmpty(guestToken)) return NotFound();

        var url = $"{Request.Scheme}://{Request.Host}/Payment/Checkout/{reservationId}?t={Uri.EscapeDataString(guestToken)}&currency={currency}";
        if (mode == "deposit") url += "&mode=deposit";
        Response.Headers.CacheControl = "no-store";
        return Json(new { url });
    }

    [HttpPost("ReconcilePayment")]
    [ValidateAntiForgeryToken]
    [RequirePermission("payments.refund")]
    public async Task<IActionResult> ReconcilePayment(int paymentId, int reservationId)
    {
        if (!ModelState.IsValid || reservationId <= 0 || paymentId <= 0) return BadRequest();
        if (!(await _paymentManagementService.GetPaymentsAsync(reservationId)).Any(p => p.Id == paymentId)) return NotFound();
        var result = await _paymentManagementService.ReconcileReviewRequiredAsync(paymentId, reservationId, User.Identity?.Name ?? "?");
        if (result.Success) TempData["SuccessMessage"] = "Ödeme iyzico üzerinden doğrulandı ve rezervasyona işlendi.";
        else TempData["ErrorMessage"] = result.ErrorMessage ?? "Ödeme incelemede kaldı.";
        return RedirectToAction(nameof(Detail), null, new { id = reservationId }, "paymentHistory");
    }

    [HttpPost("RefundPayment")]
    [ValidateAntiForgeryToken]
    [RequirePermission("payments.refund")]
    public async Task<IActionResult> RefundPayment(PaymentRefundForm form)
    {
        if (form.ReservationId <= 0 || form.PaymentId <= 0)
        {
            TempData["ErrorMessage"] = "Geçersiz ödeme veya rezervasyon bilgisi.";
            return RedirectToAction(nameof(Index));
        }

        if (!ModelState.IsValid || !TryParseMoney(form.AmountText, out var amount))
        {
            TempData["ErrorMessage"] = "İade tutarı geçerli değil. Örnek format: 1,00";
            return RedirectToAction(nameof(Detail), new { id = form.ReservationId });
        }

        var payment = (await _paymentManagementService.GetPaymentsAsync(form.ReservationId)).SingleOrDefault(p => p.Id == form.PaymentId);
        if (payment == null) return NotFound();
        if (form.Scope is not (null or "room" or "group")
            || (payment.IsGroupPayment && form.Type is "Refund" or "Cancel" && form.Scope == null)
            || (form.Scope == "room" && (!payment.IsGroupPayment || form.Type != "Refund")))
        {
            TempData["ErrorMessage"] = "Geçerli bir iade kapsamı seçin. Oda payı yalnız grup iadesinde kullanılabilir.";
            return RedirectToAction(nameof(Detail), new { id = form.ReservationId });
        }
        var result = await _paymentManagementService.RefundPaymentAsync(new PaymentRefundRequestDto
        {
            PaymentId = form.PaymentId,
            ContextReservationId = form.ReservationId,
            TargetReservationId = form.Scope == "room" ? form.ReservationId : null,
            Amount = amount,
            Type = form.Type,
            Reason = form.Reason,
            Description = form.Description,
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1",
            CreatedBy = User.Identity?.Name
        });

        if (result.Success)
        {
            TempData["SuccessMessage"] = result.Type == "Cancel"
                ? "Ödeme iptal işlemi başarıyla tamamlandı."
                : $"Ödeme iadesi başarıyla tamamlandı. Tutar: {MoneyFormat.N2(result.Amount)} {result.Currency}";
        }
        else
        {
            TempData["ErrorMessage"] = result.ErrorMessage ?? "Ödeme iade/iptal işlemi başarısız oldu.";
        }

        return RedirectToAction(nameof(Detail), new { id = form.ReservationId });
    }

    // Sonucu bilinmeyen iade kararı (Heritage, satış 5c): yönetici sağlayıcı panelinden bakıp "gerçekleşti/gerçekleşmedi" der.
    [HttpPost("ResolveRefund")]
    [ValidateAntiForgeryToken]
    [RequirePermission("payments.refund")]
    public async Task<IActionResult> ResolveRefund(int reservationId, int refundId, bool applied)
    {
        if (!(await _paymentManagementService.GetRefundHistoryAsync(reservationId)).Any(r => r.Id == refundId)) return NotFound();
        var (success, error) = await _paymentManagementService.ResolveRefundAsync(refundId, applied, User.Identity?.Name ?? "?");
        if (success)
            TempData["SuccessMessage"] = applied
                ? "İade gerçekleşmiş olarak kaydedildi."
                : "İade gerçekleşmemiş olarak kapatıldı; ödeme yeniden iade edilebilir.";
        else
            TempData["ErrorMessage"] = error;
        return RedirectToAction(nameof(Detail), new { id = reservationId });
    }

    private static bool TryParseMoney(string? value, out decimal amount)
        => MoneyInput.TryParse(value, out amount);

    private async Task PopulateFilterDropdowns()
    {
        var rooms = await _roomService.GetAllActiveRoomsAsync();
        ViewBag.Rooms = rooms.Select(r => new SelectListItem
        {
            Value = r.Id.ToString(),
            Text = $"Oda {r.RoomCode}"
        }).ToList();

        ViewBag.Statuses = Enum.GetValues<ReservationStatus>()
            .Select(s => new SelectListItem { Value = ((int)s).ToString(), Text = GetStatusText(s) }).ToList();

        // Heritage: kaynaklar panelden yönetilir (Tanım Listeleri); filtrede pasifler de var (eski kayıtlar).
        ViewBag.Sources = (await LookupItemsAsync(LookupKind.ReservationSource))
            .Select(s => new SelectListItem { Value = s.Code, Text = s.IsActive ? s.NameTr : s.NameTr + " (pasif)" }).ToList();

        ViewBag.PaymentStatuses = Enum.GetValues<PaymentFilterOption>()
            .Select(p => new SelectListItem { Value = ((int)p).ToString(), Text = GetPaymentFilterText(p) }).ToList();
    }

    private static string GetPaymentFilterText(PaymentFilterOption p) => p switch
    {
        PaymentFilterOption.Incomplete => "Tamamlanmamış (Kısmi + Hiç Ödenmemiş)",
        PaymentFilterOption.Unpaid => "Hiç Ödenmemiş",
        PaymentFilterOption.Partial => "Kısmi Ödenmiş",
        PaymentFilterOption.FullyPaid => "Tam Ödenmiş",
        _ => p.ToString()
    };

    private async Task PopulateCreateDropdowns()
    {
        await PopulateEditDropdowns();
        ViewBag.RatePlans = _ratePlans == null ? new List<ActiveRatePlan>() : await _ratePlans.GetActiveAsync();
        // Oda kartları ve "+ oda" seçenekleri (ad, kişi/çocuk sınırı). Standart seçeneğinin pansiyon adı odanın
        // "Standart fiyata kahvaltı dahil" kutusundan (plan listesinde gösterilir).
        var activeRooms = (await _roomService.GetAllActiveRoomsAsync()).ToList();
        ViewBag.ActiveRooms = activeRooms;
        ViewBag.BreakfastRoomIds = activeRooms.Where(r => r.PriceIncludesBreakfast).Select(r => r.Id).ToList();
    }

    private async Task PopulateEditDropdowns(ReservationStatus? lockedStatus = null, string? currentSource = null, string? currentPayment = null)
    {
        var rooms = await _roomService.GetAllActiveRoomsAsync();
        ViewBag.Rooms = rooms.Select(r => new SelectListItem
        {
            Value = r.Id.ToString(),
            Text = $"{r.Name} (Oda {r.RoomCode})"
        }).ToList();

        var statuses = lockedStatus.HasValue
            ? new[] { lockedStatus.Value }
            : Enum.GetValues<ReservationStatus>();

        ViewBag.Statuses = statuses
            .Select(s => new SelectListItem { Value = ((int)s).ToString(), Text = GetStatusText(s) }).ToList();

        ViewBag.StatusLocked = lockedStatus.HasValue;

        ViewBag.Sources = await LookupOptionsAsync(LookupKind.ReservationSource, currentSource);
        ViewBag.PaymentMethods = await LookupOptionsAsync(LookupKind.PaymentMethod, currentPayment);

        var maximumChildCountValue = await _settingService.GetValueAsync("maximum_child_count");
        ViewBag.MaximumChildCount = int.TryParse(maximumChildCountValue, out var maximumChildCount)
            ? Math.Clamp(maximumChildCount, 0, 8)
            : 4;

        ViewBag.ChildMaxAge = (await ChildPolicy.LoadAsync(_settingService)).MaxChildAge;
    }

    // Heritage tanım listeleri. Servis yoksa (birim testte HttpContext yok) varsayılan tanımlar.
    private async Task<IReadOnlyList<LookupItem>> LookupItemsAsync(LookupKind kind) =>
        HttpContext?.RequestServices?.GetService<ILookupService>() is { } lookups
            ? await lookups.GetAsync(kind)
            : LookupCodes.System.Where(d => d.Kind == kind)
                .Select(d => new LookupItem { Kind = kind, Code = d.Code, NameTr = d.NameTr, IsSystem = d.Protected, SortOrder = d.SortOrder })
                .ToList();

    // Heritage: aktif tanımlar + kaydın mevcut değeri (pasife alınmış olsa da seçili kalsın). Tanımı silinmiş kod (ör. silinen
    // OTA'dan gelmiş rezervasyon) da seçenek olarak eklenir; aksi halde form ilk seçeneği gönderir ve kayıt sessizce başka
    // bir değere dönerdi.
    private async Task<List<SelectListItem>> LookupOptionsAsync(LookupKind kind, string? current)
    {
        var items = await LookupItemsAsync(kind);
        var options = items
            .Where(x => x.IsActive || x.Code == current)
            .Select(x => new SelectListItem { Value = x.Code, Text = x.IsActive ? x.NameTr : x.NameTr + " (pasif)" })
            .ToList();
        if (!string.IsNullOrEmpty(current) && items.All(x => x.Code != current))
            options.Add(new SelectListItem { Value = current, Text = current + " (tanımı silinmiş)" });
        return options;
    }

    /// <summary>Panel formundan gelen kaynak/ödeme kodu tanımlı ve aktif mi (değişmediyse pasif ya da silinmiş olabilir)?</summary>
    private async Task ValidateLookupsAsync(string? source, string? payment, string? oldSource = null, string? oldPayment = null)
    {
        if (source != oldSource && !(await LookupItemsAsync(LookupKind.ReservationSource)).Any(x => x.IsActive && x.Code == source))
            ModelState.AddModelError(nameof(ReservationEditDto.Source), "Geçerli bir kaynak seçin.");
        if (payment != oldPayment && !(await LookupItemsAsync(LookupKind.PaymentMethod)).Any(x => x.IsActive && x.Code == payment))
            ModelState.AddModelError(nameof(ReservationEditDto.PaymentMethod), "Geçerli bir ödeme yöntemi seçin.");
    }

    private async Task ValidateChildCountAsync(int childCount, string key = nameof(ReservationEditDto.ChildCount))
    {
        var value = await _settingService.GetValueAsync("maximum_child_count");
        var maximum = int.TryParse(value, out var parsed) ? Math.Clamp(parsed, 0, 8) : 4;
        if (childCount < 0 || childCount > maximum)
            ModelState.AddModelError(key, $"Çocuk sayısı 0-{maximum} arasında olmalıdır.");
    }

    private async Task ValidateChildAgesAsync(List<int>? ages, int childCount, bool allowMissing = false,
        string key = nameof(ReservationEditDto.ChildAges))
    {
        var error = (await ChildPolicy.LoadAsync(_settingService)).ValidateAgesTr(ages, childCount, allowMissing);
        if (error != null)
            ModelState.AddModelError(key, error);
    }

    private static string GetStatusText(ReservationStatus s) => s switch
    {
        ReservationStatus.Pending => "Bekliyor",
        ReservationStatus.Confirmed => "Onaylı",
        ReservationStatus.CheckedIn => "Konaklıyor",
        ReservationStatus.CheckedOut => "Çıkış Yaptı",
        ReservationStatus.Cancelled => "İptal",
        ReservationStatus.NoShow => "Gelmedi",
        _ => "Bilinmiyor"
    };

   
    [HttpGet("GetForQuickEdit")]
    [RequirePermission("reservations.edit")]
    public async Task<IActionResult> GetForQuickEdit(int id)
    {
        var res = await _reservationService.GetForEditAsync(id);
        if (res == null) return NotFound();

        return Json(new
        {
            guestName = res.GuestName,
            guestPhone = res.GuestPhone,
            guestCount = res.GuestCount,
            childCount = res.ChildCount,
            childAges = res.ChildAges ?? [],
            checkIn = res.CheckInDate.ToString("yyyy-MM-dd"),
            checkOut = res.CheckOutDate.ToString("yyyy-MM-dd"),
            source = res.Source,
            paymentMethod = res.PaymentMethod,
            totalPrice = res.TotalPrice,
            paidAmount = res.PaidAmount,
            status = (int)res.Status,
            notes = res.Notes ?? "",
            // Optimistic concurrency token for QuickEdit; a string because ticks exceed JavaScript's safe integers.
            version = res.Version?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    // ===== Günlük KBS (Heritage) — bugün giren, konaklayan ve çıkan rezervasyonların konaklayanları =====
    // Konaklayan kimlik bilgileri kişisel veridir: yalnız yetkili (Staff değil, StaffLeastPrivilege) görür ve düzenler.
    // KBS bildirimi otelin Site Ayarları → Modüller'deki bağlantı bilgileriyle (Jandarma SOAP). Pasaport OCR sonraki dilimde.
    private IReservationGuestService GuestService => HttpContext.RequestServices.GetRequiredService<IReservationGuestService>();
    private IKbsIntegrationService Kbs => HttpContext.RequestServices.GetRequiredService<IKbsIntegrationService>();

    [HttpGet("KbsDaily")]
    [RequirePermission("reservations.view")]
    public Task<IActionResult> KbsDaily(string? filter = null, int? add = null) => KbsDailyPageAsync(filter, add);

    // Konaklayan aksiyonlarından sonra: Günlük KBS'deki karta (#res-{id}, filtre korunur) ya da yerel returnUrl'e dön.
    private IActionResult RedirectAfterGuestAction(string? returnUrl, int? cardId = null, bool openAdd = false) =>
        KbsReturn(returnUrl, cardId, openAdd);

    [HttpPost("Guest/Add")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddGuest(ReservationGuestInputDto dto, string? returnUrl)
    {
        var (success, error) = ModelState.IsValid ? await GuestService.AddAsync(dto) : (false, ModelErrors());
        // Başarıda "Oda 102: 2 kişiden 1'i eklendi."; eksik kişi kaldıysa (ya da hata varsa) form aynı kartta açık kalır.
        var (message, stillMissing) = success ? await GuestAddedAsync(dto.ReservationId) : (error ?? "Konaklayan eklenemedi.", true);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = message;
        return RedirectAfterGuestAction(returnUrl, dto.ReservationId, openAdd: stillMissing);
    }

    [HttpPost("Guest/Edit")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EditGuest(int guestId, ReservationGuestInputDto dto, string? returnUrl)
    {
        var (success, error) = ModelState.IsValid ? await GuestService.UpdateAsync(guestId, dto) : (false, ModelErrors());
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? "Konaklayan bilgisi güncellendi." : error;
        return RedirectAfterGuestAction(returnUrl, dto.ReservationId);
    }

    [HttpPost("Guest/Delete")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteGuest(int guestId, string? returnUrl, int? cardId = null)
    {
        var (success, error) = await GuestService.DeleteAsync(guestId);
        TempData[success ? "SuccessMessage" : "ErrorMessage"] = success ? "Konaklayan silindi." : error;
        return RedirectAfterGuestAction(returnUrl, cardId);
    }

    [HttpPost("Guest/KbsEntry")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendGuestKbsEntry(int guestId, string? returnUrl, int? cardId = null)
    {
        var result = await Kbs.SendEntryAsync(guestId, HttpContext.RequestAborted);
        TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
            ? "KBS giriş bildirimi başarıyla gönderildi."
            : $"KBS giriş bildirimi başarısız: {result.Message}";
        return RedirectAfterGuestAction(returnUrl, cardId);
    }

    [HttpPost("Guest/KbsExit")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendGuestKbsExit(int guestId, string? returnUrl, int? cardId = null)
    {
        var result = await Kbs.SendExitAsync(guestId, HttpContext.RequestAborted);
        TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
            ? "KBS çıkış bildirimi başarıyla gönderildi."
            : $"KBS çıkış bildirimi başarısız: {result.Message}";
        return RedirectAfterGuestAction(returnUrl, cardId);
    }

    // Heritage: hatalı girilen konaklayan bilgisini KBS'te güncelle (yalnız girişi yapılmışsa).
    [HttpPost("Guest/KbsUpdate")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendGuestKbsUpdate(int guestId, string? returnUrl, int? cardId = null)
    {
        var result = await Kbs.SendUpdateAsync(guestId, HttpContext.RequestAborted);
        TempData[result.Success ? "SuccessMessage" : "ErrorMessage"] = result.Success
            ? "KBS kayıt güncelleme bildirimi başarıyla gönderildi."
            : $"KBS güncelleme başarısız: {result.Message}";
        return RedirectAfterGuestAction(returnUrl, cardId);
    }

    // Heritage: rezervasyondaki tüm konaklayanlara tek seferde; zaten bildirilenler atlanır. op: Entry | Exit
    [HttpPost("Guest/KbsBulk")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendKbsBulk(int reservationId, KbsOperation op, string? returnUrl)
    {
        if (op is not (KbsOperation.Entry or KbsOperation.Exit)) return BadRequest();
        var result = await Kbs.SendBulkAsync(reservationId, op, HttpContext.RequestAborted);
        var label = op == KbsOperation.Entry ? "giriş" : "çıkış";
        if (result.Total == 0)
            TempData["ErrorMessage"] = "Bu rezervasyonda konaklayan bulunmuyor.";
        else if (result.Failed == 0)
            TempData["SuccessMessage"] = $"Toplu KBS {label}: {result.Succeeded} gönderildi, {result.Skipped} atlandı.";
        else
            TempData["ErrorMessage"] = $"Toplu KBS {label}: {result.Succeeded} başarılı, {result.Failed} başarısız, {result.Skipped} atlandı. İlk hata: {result.FirstError}";
        return RedirectAfterGuestAction(returnUrl, reservationId);
    }

    // Modül (platform açar) ve bu otel için Vision kimliği (platformun girdiği otel anahtarı ya da platform hesabı) birlikte gerekir.
    private async Task<bool> OcrAvailableAsync() =>
        HttpContext.RequestServices.GetService<IModuleService>() is { } modules
        && await modules.IsEnabledAsync(ModuleKeys.PassportOcr)
        && HttpContext.RequestServices.GetService<IPassportOcrService>() is { } ocr
        && await ocr.IsConfiguredAsync(HttpContext.RequestAborted);

    public const long OcrMaxFileBytes = 12_000_000;

    // Yüklenen dosya: boş değil, en çok 12 MB, görüntü ya da PDF. Ham dosya saklanmaz (bellekte işlenir).
    private static string? OcrFileError(IFormFile? file)
    {
        if (file == null || file.Length == 0) return "Dosya seçilmedi.";
        if (file.Length > OcrMaxFileBytes) return "Dosya 12 MB'tan büyük olamaz.";
        var type = file.ContentType ?? "";
        return type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || type.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            ? null
            : "Yalnızca görüntü (JPG/PNG) veya PDF yükleyin.";
    }

    private static async Task<byte[]> ReadAllAsync(IFormFile file, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    // Heritage: pasaport fotoğrafı/PDF'inden MRZ okunur, alanlar yetkiliye kontrol için döner (kayıt AddBatch/AddGuest ile).
    [HttpPost("Guest/OcrPassport")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(13_000_000)]
    public async Task<IActionResult> OcrPassport(IFormFile? file)
    {
        if (!await OcrAvailableAsync())
            return Json(new PassportOcrResultDto { Success = false, Error = "Pasaport okuma bu otel için açık değil." });
        if (OcrFileError(file) is { } fileError)
            return Json(new PassportOcrResultDto { Success = false, Error = fileError });
        try
        {
            var ocr = HttpContext.RequestServices.GetRequiredService<IPassportOcrService>();
            return Json(await ocr.ExtractAsync(await ReadAllAsync(file!, HttpContext.RequestAborted), file!.ContentType ?? "", HttpContext.RequestAborted));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HttpContext.RequestServices.GetService<ILogger<ReservationManagementController>>()?.LogError(ex, "Pasaport okuma hatası");
            return Json(new PassportOcrResultDto { Success = false, Error = "Pasaport okunurken sunucu hatası oluştu." });
        }
    }

    // Heritage: T.C. kimlik kartı ön yüzünden 11 haneli kimlik no (kontrol haneli); KBS Türk kimlikte yalnız numarayı ister.
    [HttpPost("Guest/OcrTc")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(13_000_000)]
    public async Task<IActionResult> OcrTc(IFormFile? file)
    {
        if (!await OcrAvailableAsync())
            return Json(new { success = false, tcNumber = (string?)null, error = "Kimlik okuma bu otel için açık değil." });
        if (OcrFileError(file) is { } fileError)
            return Json(new { success = false, tcNumber = (string?)null, error = fileError });
        try
        {
            var ocr = HttpContext.RequestServices.GetRequiredService<IPassportOcrService>();
            var (ok, tc, error) = await ocr.ExtractTcNumberAsync(await ReadAllAsync(file!, HttpContext.RequestAborted),
                file!.ContentType ?? "", HttpContext.RequestAborted);
            return Json(new { success = ok, tcNumber = tc, error });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            HttpContext.RequestServices.GetService<ILogger<ReservationManagementController>>()?.LogError(ex, "Kimlik okuma hatası");
            return Json(new { success = false, tcNumber = (string?)null, error = "Kimlik okunurken sunucu hatası oluştu." });
        }
    }

    public const int BatchMaxGuests = 20;

    // Heritage: okunan pasaportların onay listesinden toplu ekleme; her satır AddAsync doğrulamasından geçer.
    [HttpPost("Guest/AddBatch")]
    [RequirePermission("reservations.edit")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddGuestsBatch(int reservationId, string? guestsJson)
    {
        List<ReservationGuestInputDto>? guests;
        try
        {
            guests = System.Text.Json.JsonSerializer.Deserialize<List<ReservationGuestInputDto>>(guestsJson ?? "",
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (System.Text.Json.JsonException)
        {
            return Json(new { added = 0, failed = 0, errors = new[] { "Veri okunamadı." } });
        }
        if (guests == null || guests.Count == 0)
            return Json(new { added = 0, failed = 0, errors = new[] { "Eklenecek konaklayan yok." } });
        if (guests.Count > BatchMaxGuests)
            return Json(new { added = 0, failed = 0, errors = new[] { $"Tek seferde en çok {BatchMaxGuests} konaklayan eklenebilir." } });

        var added = 0;
        var errors = new List<string>();
        // results: gönderilen sıraya göre satır sonucu; ekran eklenen satırları kaldırır, kalanları düzeltmeleriyle tutar.
        var results = new List<object>();
        for (var i = 0; i < guests.Count; i++)
        {
            var g = guests[i];
            if (g == null) { results.Add(new { index = i, ok = false, error = "Satır boş." }); continue; }
            g.ReservationId = reservationId;
            g.DocumentType = GuestDocumentType.Passport;   // okuma akışı yalnız yabancı pasaport içindir
            var (ok, err) = await GuestService.AddAsync(g);
            if (ok) added++;
            else errors.Add($"{g.FirstName} {g.LastName}: {err}");
            results.Add(new { index = i, ok, error = ok ? null : err });
        }
        return Json(new { added, failed = errors.Count, errors, results });
    }

    private string ModelErrors() =>
        string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));

    public class PaymentRefundForm
    {
        public int ReservationId { get; set; }
        public int PaymentId { get; set; }
        public string? AmountText { get; set; }
        public string? Scope { get; set; }
        public string Type { get; set; } = "Refund";
        public string Reason { get; set; } = "OTHER";
        public string? Description { get; set; }
    }
}
