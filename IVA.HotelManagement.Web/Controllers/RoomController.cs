using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace IVA.HotelManagement.Web.Controllers;

public class RoomController : Controller
{
    private readonly IRoomService _roomService;
    private readonly ICalendarService _calendarService;
    private readonly ICancellationPolicyService _policyService;
    private readonly ITranslator _translator;
    private readonly IReservationService _reservationService;
    private readonly ISiteSettingService _settingService;

    public RoomController(IRoomService roomService, ICalendarService calendarService,
        ICancellationPolicyService policyService, ITranslator translator, IReservationService reservationService,
        ISiteSettingService settingService)
    {
        _roomService = roomService;
        _calendarService = calendarService;
        _policyService = policyService;
        _translator = translator;
        _reservationService = reservationService;
        _settingService = settingService;
    }

    // Heritage: oda listesi arama filtresi olmadan; müsaitlik ana sayfa araması ve rezervasyon adımında.
    public async Task<IActionResult> Index()
    {
        var lang = HttpContext.Items["Lang"]?.ToString() ?? "tr";
        var rooms = await _roomService.GetAllActiveRoomsAsync(lang);
        return View(rooms);
    }

    public async Task<IActionResult> Details(int id, DateTime? checkIn, DateTime? checkOut, int? guests, int? children,
        string? childAges = null)
    {
        var lang = HttpContext.Items["Lang"]?.ToString() ?? "tr";
        var room = await _roomService.GetRoomDetailAsync(id, lang);
        if (room == null || !room.IsActive) return NotFound();

        ViewData["MetaDescription"] = !string.IsNullOrWhiteSpace(room.Description)
            ? room.Description
            : $"{room.Name} için müsaitlik, fiyat ve rezervasyon bilgilerini inceleyin.";
        ViewData["OgImage"] = room.ImageUrl ?? room.Images.FirstOrDefault()?.FilePath;

        // Heritage: adreste gelen tarih/kişi seçimi rezervasyona taşınır (takvimden seçilince JS günceller).
        var prefill = IVA.HotelManagement.Web.Models.RoomBookingPrefill.From(checkIn, checkOut, guests, children, childAges);
        ViewBag.BookingPrefill = prefill;

        // Tek rezervasyon kutusu (docs/GUEST_ROOM_CARDS.md §6): kişi seçiminin sınırları sihirbazla aynı (oda kapasitesi,
        // odanın ve otelin çocuk sınırı). Adreste tarih geldiyse ilk toplam ve koşul StayQuote'un hesabından basılır.
        var settings = await _settingService.GetAllAsync();
        var maxChildren = Math.Max(0, Math.Min(room.MaxChildren, ReservationController.GetMaximumChildCount(settings)));
        var adults = StayAdults(room, prefill.Guests);
        var childCount = Math.Clamp(prefill.Children ?? 0, 0, maxChildren);
        var ages = prefill.ChildAges is { } list && list.Count == childCount ? list : Array.Empty<int>();
        IVA.HotelManagement.Web.Models.RoomStayQuote? stay = null;
        if (prefill.CheckIn.HasValue && prefill.CheckOut.HasValue && (childCount == 0 || ages.Count == childCount))
            stay = await QuoteStayAsync(room, prefill.CheckIn.Value, prefill.CheckOut.Value, adults, childCount, ages, null, null);
        ViewBag.BookingBox = new IVA.HotelManagement.Web.Models.RoomBookingBox(adults, Math.Max(1, room.Capacity), childCount, maxChildren, ages, stay);

        // Tarih seçilmeden önce GENEL kural (somut tarih yok). Eskiden "bugün + 30 gün" girişi varsayılıyordu: 18–20 Kasım
        // seçen misafir Aralık tarihli ücretsiz iptal görüyordu. Tarih seçilince koşul StayQuote'tan (kayıtla aynı hesap) gelir.
        ViewBag.CancellationSummary = await _policyService.BuildGeneralSummaryAsync();

        return View(room);
    }

    /// <summary>
    /// Oda detayı: seçilen tarihler için toplam ve iptal koşulu. Rezervasyon sihirbazının fiyat dökümüyle AYNI hesaptan
    /// (ReservationService.QuoteAsync: müsaitlik, kalış kuralı, sezon fiyatı, ek kişi, koşul) — JS hiçbir şey hesaplamaz.
    /// Kişi sayısı adresten (sihirbaza da o taşınır); yoksa sihirbazın varsayılanı (2, oda kapasitesiyle sınırlı).
    /// Sihirbazın oda penceresi bu odaya yazacağı çocuk sayısını, yaşlarını ("3,8") ve fiyat planını da verir: çocuk ücreti
    /// ve plan yüzdesi toplamı değiştirir, seçimden sonraki fiyat dökümüyle aynı sonuç için gereklidir. Çocuk varsa yaşlar
    /// zorunludur (kayıttaki kural); eksikse teklif geçersiz döner. Çok odalı seçimde policyGuests grubun toplam yetişkinidir.
    /// Salt okunur GET; tenant kapsamı servislerin sorgu filtresinden, hız sınırı sihirbazın denetim uçlarıyla aynı.
    /// Oda sayfası adreste tarih geldiğinde ilk tutarı aynı yoldan (QuoteStayAsync) sunucuda basar.
    /// </summary>
    [HttpGet]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> StayQuote(int roomId, DateTime checkIn, DateTime checkOut, int? guests = null,
        int? children = null, string? childAges = null, int? ratePlanId = null, int? policyGuests = null)
    {
        checkIn = checkIn.Date;
        checkOut = checkOut.Date;
        var ages = ChildPolicy.ParseAges(childAges);
        var childCount = children ?? 0;
        if (!ModelState.IsValid || checkIn >= checkOut || checkIn < DateTime.Today || checkIn > DateTime.Today.AddYears(2)
            || ages == null || childCount < 0 || childCount > 20 || ages.Count > 20)
            return Json(new { success = false, code = "Invalid", error = _translator["validation.invalid_dates"] });

        var room = await _roomService.GetRoomDetailAsync(roomId);
        if (room == null || !room.IsActive)
            return Json(new { success = false, code = "Invalid", error = _translator["validation.villa_not_found"] });

        var stay = await QuoteStayAsync(room, checkIn, checkOut, StayAdults(room, guests), childCount, ages, ratePlanId, policyGuests);
        if (!stay.Success)
            return Json(new { success = false, code = stay.Code, error = stay.Error });

        return Json(new
        {
            success = true,
            nights = stay.Nights,
            guestCount = stay.GuestCount,
            childCount = stay.ChildCount,
            childFee = stay.ChildFee,
            total = stay.Total,
            policyText = stay.PolicyText,
            // Son ücretsiz iptal günü; girişe çok az kaldıysa (hak yok) ya da koşul yoksa null.
            freeUntil = stay.FreeUntil,
            freeCancellationPassed = stay.FreeCancellationPassed
        });
    }

    // Kişi sayısı yoksa ya da odaya sığmıyorsa sihirbazın varsayılanı (2, oda kapasitesiyle sınırlı).
    private static int StayAdults(RoomDetailDto room, int? guests) =>
        guests is >= 1 && guests <= room.Capacity ? guests.Value : Math.Max(1, Math.Min(2, room.Capacity));

    // StayQuote ile oda sayfasının ilk tutarı TEK yoldan: ReservationService.QuoteAsync (kayıtla aynı hesap).
    private async Task<IVA.HotelManagement.Web.Models.RoomStayQuote> QuoteStayAsync(RoomDetailDto room, DateTime checkIn, DateTime checkOut,
        int adults, int childCount, IReadOnlyList<int> ages, int? ratePlanId, int? policyGuests)
    {
        var quote = await _reservationService.QuoteAsync(new[]
        {
            new ReservationCreateDto
            {
                RoomId = room.Id, CheckInDate = checkIn.Date, CheckOutDate = checkOut.Date,
                GuestCount = adults, ChildCount = childCount, ChildAges = ages.ToList(),
                RatePlanId = ratePlanId is > 0 ? ratePlanId : null, Source = ReservationSources.Direct,
                // Çok odalı seçimde koşul grubun toplam yetişkiniyle seçilir (sihirbazın Quote'u gibi); tek odada verilmez.
                PolicyGuestCount = policyGuests is > 0 && policyGuests > adults && policyGuests <= 100 ? policyGuests : null
            }
        });
        if (!quote.Success)
            return IVA.HotelManagement.Web.Models.RoomStayQuote.Failed(quote.Code.ToString(), quote.Error);

        var line = quote.Rooms[0];
        var policy = line.Policy;
        return new IVA.HotelManagement.Web.Models.RoomStayQuote(true, null, null, line.Nights, adults, line.ChildCount, line.ChildFee,
            quote.Total, line.PolicyText,
            policy == null || policy.FreeCancellationAlreadyPassed ? null : policy.FreeCancellationUntil.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            policy?.FreeCancellationAlreadyPassed ?? false);
    }

    /// <summary>
    /// Müşteri: Oda müsaitlik takvimi JSON API
    /// </summary>
    [HttpGet]
    [EnableRateLimiting("availabilityByIp")]
    public async Task<IActionResult> Availability(int roomId, int year, int month)
    {
        if (month < 1 || month > 12 || year < 2020 || year > 2035)
            return Json(new { error = true });

        var data = await _calendarService.GetPublicRoomCalendarAsync(roomId, year, month);
        return Json(data);
    }

    [HttpGet("/Room/Calendar/{roomCode}.ics")]
    public async Task<IActionResult> ExportCalendar(string roomCode)
    {
        var ical = await _calendarService.GenerateICalAsync(roomCode);
        if (string.IsNullOrEmpty(ical))
            return NotFound();

        return Content(ical, "text/calendar", System.Text.Encoding.UTF8);
    }
}
