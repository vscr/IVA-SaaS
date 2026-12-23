using System.Globalization;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Helpers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;

namespace IVA.HotelManagement.Web.Controllers;

// Misafir rezervasyonu: Heritage rezervasyon sihirbazı (CreateWizard). Oda arama SearchRooms, odanın güncel müsaitliği ve
// hizmetleri CheckAvailability, fiyat dökümü Quote, kayıt Create; hepsi kayıtla AYNI hesaptan (ReservationService).
public class ReservationController : Controller
{
    private readonly IReservationService _reservationService;
    private readonly IRoomService _roomService;
    private readonly IRoomPricingService _pricingService;
    private readonly IReservationNotificationService _notificationService;
    private readonly ISiteSettingService _settingService;
    private readonly ITranslator _translator;
    private readonly IReservationPdfService _pdfService;
    private readonly IExtraServiceService _extraServiceService;
    private readonly ICalendarService _calendarService;
    private readonly IModuleService _moduleService;
    private readonly ICancellationPolicyService? _cancellationPolicyService;
    private readonly IRatePlanService? _ratePlans;   // Heritage fiyat planları
    private readonly IStayRuleService? _stayRules;   // Heritage kalış kuralları (en az gece, giriş/çıkış kapalı gün)
    private readonly IPageService? _pages;           // yasal metinler (CMS sayfası)
    private readonly IOptions<PaymentSettings>? _payment;
    private readonly IOnlinePaymentAvailability? _onlinePayment;
    private readonly IReservationTrackingService? _tracking; // misafir takip sayfası (Heritage)

    public ReservationController(
        IReservationService reservationService,
        IRoomService roomService,
        IRoomPricingService pricingService,
        IReservationNotificationService notificationService,
        ISiteSettingService settingService,
        ITranslator translator,
        IReservationPdfService pdfService,
        IExtraServiceService extraServiceService,
        ICalendarService calendarService,
        IModuleService moduleService,
        ICancellationPolicyService? cancellationPolicyService = null,
        IRatePlanService? ratePlans = null,
        IStayRuleService? stayRules = null,
        IPageService? pages = null,
        IOptions<PaymentSettings>? payment = null,
        IOnlinePaymentAvailability? onlinePayment = null,
        IReservationTrackingService? tracking = null)
    {
        _reservationService = reservationService;
        _roomService = roomService;
        _pricingService = pricingService;
        _notificationService = notificationService;
        _settingService = settingService;
        _translator = translator;
        _pdfService = pdfService;
        _extraServiceService = extraServiceService;
        _calendarService = calendarService;
        _moduleService = moduleService;
        _cancellationPolicyService = cancellationPolicyService;
        _ratePlans = ratePlans;
        _stayRules = stayRules;
        _pages = pages;
        _payment = payment;
        _onlinePayment = onlinePayment;
        _tracking = tracking;
    }

    private string Lang => HttpContext.Items["Lang"]?.ToString() ?? "tr";

    // ===== GET: SİHİRBAZ =====
    // Ana sayfadaki arama checkIn/checkOut/guests/children(/childAges) ile gelir; geçerliyse sihirbaz dolu açılır ve oda
    // önerileri hemen yüklenir. Oda detayındaki takvim yalnız tarihleri getirir. Geçersiz değer sessizce yok sayılır.
    public async Task<IActionResult> Create(int? roomId, DateTime? checkIn, DateTime? checkOut, int? guests, int? children,
        string? childAges = null)
    {
        var settings = await _settingService.GetAllAsync();
        await PopulateDropdowns(settings);

        // Adreste geçerli tarih yoksa giriş otelin BUGÜNÜ, çıkış ertesi gün (sunucu UTC çalışır; DateTime.Today
        // 00:00-03:00 arası Türkiye'de bir önceki günü verirdi). Geçmiş tarih sınırları aşağıda değişmeden kalır.
        var hotelToday = HttpContext == null ? DateTime.Today : HotelClock.Today(HttpContext);
        var dto = new ReservationCreateDto
        {
            CheckInDate = hotelToday,
            CheckOutDate = hotelToday.AddDays(1),
            GuestCount = 2,
            Source = ReservationSources.Direct
        };

        // Sınırlar çoklu odayı kapsar (toplam kapasite / toplam çocuk limiti, en fazla 12); çocuk sayısı ayrıca otelin
        // "en fazla çocuk" ayarıyla sınırlı (SaaS).
        var activeRooms = (await _roomService.GetAllActiveRoomsAsync()).ToList();
        var childPolicy = ChildPolicy.FromSettings(settings);
        ViewBag.ChildPolicy = childPolicy;

        // Önseçili oda yalnız tercih olarak taşınır, üst sınırı daraltmaz (grup başka odalarla da yerleşebilir).
        var preselectedRoomId = 0;
        if (roomId.HasValue && activeRooms.Any(r => r.Id == roomId.Value))
            preselectedRoomId = roomId.Value;

        var maxGuests = Math.Max(1, Math.Min(MaxBookingGuests, activeRooms.Sum(r => r.Capacity)));
        var maxChildren = Math.Min(GetMaximumChildCount(settings), Math.Min(MaxBookingGuests, activeRooms.Sum(r => r.MaxChildren)));
        var prefillChildren = 0;

        ViewBag.HasSearchPrefill = false;
        ViewBag.HasDatePrefill = false;
        var datesValid = checkIn.HasValue && checkOut.HasValue
            && checkIn.Value.Date >= DateTime.Today
            && checkOut.Value.Date > checkIn.Value.Date
            && checkIn.Value.Date <= DateTime.Today.AddYears(2);
        if (datesValid && guests is >= 1 and <= MaxBookingGuests)
        {
            dto.CheckInDate = checkIn!.Value.Date;
            dto.CheckOutDate = checkOut!.Value.Date;
            dto.GuestCount = guests.Value;
            prefillChildren = children is > 0 ? Math.Min(children.Value, maxChildren) : 0;
            ViewBag.HasSearchPrefill = true;
        }
        else if (datesValid)
        {
            // Oda detayında takvimden seçilen tarihler kişi sayısı olmadan gelir; kişi sayısını misafir 1. adımda seçer.
            dto.CheckInDate = checkIn!.Value.Date;
            dto.CheckOutDate = checkOut!.Value.Date;
            ViewBag.HasDatePrefill = true;
        }

        // Koşul onayı kutusundaki bağlantılar — yalnız yayında olan yasal sayfalar; sürüm formda taşınır.
        var legal = await LegalDocumentsAsync();
        ViewBag.LegalDocuments = legal;
        ViewBag.TermsVersion = TermsVersion(legal);
        // Heritage: kimlik no zorunlu mu (panel ayarı + numara şifrelenebiliyor).
        ViewBag.IdentityRequired = GuestIdentity.IsRequired(settings, CanEncryptIdentity);

        ViewBag.WizardMaxGuests = maxGuests;
        ViewBag.WizardMaxChildren = maxChildren;
        ViewBag.PreselectedRoomId = preselectedRoomId;
        ViewBag.WizardChildren = prefillChildren;
        ViewBag.WizardChildAges = PrefillAges(childAges, prefillChildren, childPolicy);
        ViewBag.WizardHasExtras = await _moduleService.IsEnabledAsync(ModuleKeys.ExtraServices)
            && await _extraServiceService.AnyActiveRoomAssignmentAsync();
        return View("CreateWizard", dto);
    }

    /// <summary>Adresteki yaşlar ("3,8") yalnız çocuk sayısıyla tutuyor ve hepsi bant içindeyse ön doldurulur.</summary>
    private static List<int> PrefillAges(string? raw, int childCount, ChildPolicy policy)
    {
        var ages = ChildPolicy.ParseAges(raw);
        return ages != null && ages.Count == childCount && ages.All(policy.IsChildAge) ? ages.ToList() : new List<int>();
    }

    // ===== POST: KAYIT (AJAX, JSON döner) =====
    // Binds the public input model only: price, source, admin override, group id and terms time are server-derived.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("reservationCreateByIp")]
    public async Task<IActionResult> Create(PublicReservationRequest form)
    {
        KeepBindingErrors();
        var dto = form.ToCreateDto();
        var lang = Lang;
        var settings = await _settingService.GetAllAsync();
        ValidateReservation(dto, settings, form.IdentityType);

        // Mesafeli satış ön bilgilendirmesi (Heritage): misafir yasal metinleri onaylamadan rezervasyon oluşmaz.
        if (!form.AcceptTerms)
            ModelState.AddModelError(nameof(form.AcceptTerms), _translator["reservation.terms_required"]);

        var onlinePaymentEnabled = await CardPaymentAvailableAsync();
        if (!onlinePaymentEnabled && dto.PaymentMethod == PaymentMethods.CreditCard)
            ModelState.AddModelError(nameof(dto.PaymentMethod), _translator["reservation.err.card_unavailable"]);

        if (!ModelState.IsValid)
            return Json(new { success = false, errors = BuildErrorDictionary() });

        // Aynı gönderim kimliğiyle tekrar gönderim (yanıt kaybı, ağ kopması): ilk kaydın sonucu döner, ikinci rezervasyon açılmaz.
        var requestKey = RequestKey(form.ClientRequestId);
        if (requestKey != null && Cache?.TryGetValue(requestKey, out string? cachedRedirect) == true && cachedRedirect != null)
            return Json(new { success = true, redirectUrl = cachedRedirect });

        // Onaylanan sürüm = şu an bu dilde gösterilen yasal metinlerin özeti. Formdaki sürüm bununla aynı değilse metin form
        // açıkken değişmiştir: misafir yeni metni görmeden onayı kaydedilmez, yeniden onay istenir.
        var currentTermsVersion = TermsVersion(await LegalDocumentsAsync());
        if (!string.Equals(form.TermsVersion, currentTermsVersion, StringComparison.Ordinal))
        {
            return Json(new
            {
                success = false,
                code = "TermsChanged",
                termsVersion = currentTermsVersion,
                errors = new Dictionary<string, string> { [nameof(form.AcceptTerms)] = _translator["reservation.err.terms_changed"] }
            });
        }
        dto.TermsAcceptedAt = DateTime.UtcNow;
        dto.TermsVersion = currentTermsVersion;
        dto.TermsLanguage = lang.Length > 5 ? lang[..5] : lang;

        var (bookings, isGroup, prepareError) = await PrepareBookingsAsync(form, dto, lang);
        if (prepareError != null)
            return Json(new { success = false, errors = prepareError });

        // İade edilmez plan peşin ödeme demektir: otelde ödemeyle birlikte seçilemez.
        if (dto.PaymentMethod == PaymentMethods.PayAtHotel && _ratePlans != null)
            foreach (var booking in bookings!.Where(b => b.RatePlanId.HasValue))
                if (await _ratePlans.FindActiveAsync(booking.RatePlanId!.Value) is { NonRefundable: true })
                    return Json(new { success = false, errors = new Dictionary<string, string> { [nameof(dto.PaymentMethod)] = _translator["validation.payment_method_invalid"] } });

        // Misafirin gördüğü toplam: fiyat form açıkken değiştiyse kayıt yapılmaz, yeni tutar onaylatılır.
        if (form.ExpectedTotal.HasValue)
        {
            var quote = await _reservationService.QuoteAsync(bookings!);
            if (!quote.Success)
                return Json(new { success = false, code = quote.Code.ToString(), errors = new Dictionary<string, string> { [""] = quote.Error ?? "" } });
            if (quote.Total != form.ExpectedTotal.Value)
                return Json(new
                {
                    success = false,
                    code = "PriceChanged",
                    total = quote.Total,
                    errors = new Dictionary<string, string> { [""] = string.Format(_translator["reservation.err.price_changed"], Money(quote.Total)) }
                });
        }

        var (code, error, createdIds) = await _reservationService.CreateBookingAsync(bookings!);
        if (code != BookingQuoteCode.Ok)
            return Json(new { success = false, code = code.ToString(), errors = new Dictionary<string, string> { [""] = error ?? "" } });

        // Grubun tüm odaları tek misafir belirtecini paylaşır; onay sayfası diğer odaları sunucuda gruptan bulur.
        var accessToken = await _reservationService.GetGuestAccessTokenAsync(createdIds[0]);
        string redirectUrl;
        if (dto.PaymentMethod == PaymentMethods.CreditCard)
        {
            redirectUrl = WithLangPrefix(Url.Action("Checkout", "Payment", new { reservationId = createdIds[0], t = accessToken }), lang);
        }
        else
        {
            try
            {
                if (isGroup) await _notificationService.NotifyGroupReservationAsync(createdIds.ToList(), lang);
                else await _notificationService.NotifyNewReservationAsync(createdIds[0], lang);
            }
            catch (Exception) { Serilog.Log.Error("Reservation notification failed."); }
            redirectUrl = WithLangPrefix(Url.Action(nameof(Confirmation), new { id = createdIds[0], t = accessToken }), lang);
        }

        if (requestKey != null)
            Cache?.Set(requestKey, redirectUrl, TimeSpan.FromMinutes(30));
        return Json(new { success = true, redirectUrl });
    }

    // ===== POST: FİYAT DÖKÜMÜ (AJAX) =====
    // Sihirbazın özet kutusu toplamı buradan alır. Kayıtla AYNI hazırlık (oda listesi, kişi dağıtımı, odaya göre ek hizmet)
    // ve AYNI hesap (ReservationService.QuoteAsync); müsaitlik de kontrol edilir (sonradan dolan oda).
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> Quote(PublicReservationRequest form)
    {
        KeepBindingErrors();
        var dto = form.ToCreateDto();

        if (dto.RoomId <= 0 || dto.CheckInDate == default || dto.CheckOutDate <= dto.CheckInDate
            || dto.GuestCount < 1 || dto.GuestCount > MaxBookingGuests || dto.ChildCount < 0 || !ModelState.IsValid)
            return Json(new { success = false, code = "Invalid", error = _translator["validation.invalid_dates"] });

        var (bookings, _, prepareError) = await PrepareBookingsAsync(form, dto, Lang);
        if (prepareError != null)
            return Json(new { success = false, code = "Invalid", error = prepareError.Values.First() });

        var quote = await _reservationService.QuoteAsync(bookings!);
        if (!quote.Success)
            return Json(new { success = false, code = quote.Code.ToString(), error = quote.Error });

        // Vergi dökümü açıksa satırlar (etiketler misafirin dilinde); kapalıysa null.
        var extrasTotal = quote.Rooms.Sum(r => r.ExtraServices.Sum(e => e.TotalAmount));
        var tax = TaxBreakdown.Of(TaxPolicy.FromSettings(await _settingService.GetAllAsync()), quote.Total - extrasTotal, extrasTotal);

        var nightlyByRoom = new Dictionary<int, IReadOnlyList<(DateTime Date, decimal Price)>>();
        foreach (var r in quote.Rooms)
            nightlyByRoom[r.RoomId] = await NightlyPricesAsync(r.RoomId, dto.CheckInDate, dto.CheckOutDate, r.RoomPrice);

        // Hizmet kartları için: odada sunulan HER hizmetin bu odanın güncel kişi/gece sayısıyla tutarı (seçilmemişler
        // dahil). Seçilince toplama eklenen tutar budur — kayıtla aynı hesap (ExtraServicePrice.StayAmount).
        var extrasEnabled = await _moduleService.IsEnabledAsync(ModuleKeys.ExtraServices);
        var extraOptionsByRoom = new Dictionary<int, List<(int Id, decimal StayAmount)>>();
        foreach (var r in quote.Rooms)
            extraOptionsByRoom[r.RoomId] = extrasEnabled
                ? (await _extraServiceService.GetActiveByRoomIdAsync(r.RoomId))
                    .Select(es => (es.ExtraServiceId, ExtraServicePrice.StayAmount(es.PricingType, es.Price, r.GuestCount, r.Nights))).ToList()
                : new List<(int Id, decimal StayAmount)>();

        return Json(new
        {
            success = true,
            total = quote.Total,
            childFee = quote.Rooms.Sum(r => r.ChildFee),
            // Seçilen plan ve o planın koşulu (Standart'ta ikisi de null).
            ratePlan = quote.RatePlan == null ? null : new
            {
                id = quote.RatePlan.Id,
                name = quote.RatePlan.DisplayName,
                nonRefundable = quote.RatePlan.NonRefundable
            },
            policyText = quote.PolicyText,
            tax = tax == null ? null : new
            {
                title = _translator["tax.title"],
                lines = TaxLines.For(tax, _translator).Select(l => new { label = l.Label, amount = l.Amount })
            },
            rooms = quote.Rooms.Select(r => new
            {
                roomId = r.RoomId,
                roomName = r.RoomName,
                guestCount = r.GuestCount,
                childCount = r.ChildCount,
                childAges = r.ChildAges,
                nights = r.Nights,
                roomPrice = r.RoomPrice,
                childFee = r.ChildFee,
                total = r.Total,
                ratePlan = r.RatePlan == null ? null : new
                {
                    id = r.RatePlan.Id,
                    name = r.RatePlan.DisplayName,
                    nonRefundable = r.RatePlan.NonRefundable
                },
                // Kayda yazılacak pansiyon tipi (misafirin dilinde).
                board = BoardTypes.Code(r.Board),
                boardName = BoardTypes.Describe(r.Board, false, key => _translator[key]),
                policyText = r.PolicyText,
                nightly = nightlyByRoom[r.RoomId].Select(n => new { date = n.Date.ToString("yyyy-MM-dd"), price = n.Price }),
                extraServices = r.ExtraServices.Select(e => new
                {
                    id = e.ExtraServiceId,
                    name = e.ExtraServiceName,
                    pricingType = (int)e.PricingType,
                    unitPrice = e.Price,
                    total = e.TotalAmount
                }),
                extraOptions = extraOptionsByRoom[r.RoomId].Select(o => new { id = o.Id, stayAmount = o.StayAmount })
            })
        });
    }

    /// <summary>
    /// Oda bedelinin gecelere dökümü: sezon fiyatlarının oranıyla bölünür, kuruş farkı son geceye yazılır. Ek kişi ücreti ve
    /// plan yüzdesi oda bedelinin içindedir; geceler toplamı her zaman teklifteki oda bedeline eşittir.
    /// </summary>
    private async Task<IReadOnlyList<(DateTime Date, decimal Price)>> NightlyPricesAsync(int roomId, DateTime checkIn, DateTime checkOut, decimal roomPrice)
    {
        var nights = new List<(DateTime Date, decimal Base)>();
        for (var date = checkIn; date < checkOut; date = date.AddDays(1))
            nights.Add((date, await _pricingService.GetPriceForDateAsync(roomId, date)));

        var baseTotal = nights.Sum(n => n.Base);
        var result = new List<(DateTime Date, decimal Price)>();
        decimal assigned = 0;
        for (var i = 0; i < nights.Count; i++)
        {
            var price = i == nights.Count - 1
                ? roomPrice - assigned
                : Math.Round(baseTotal > 0 ? roomPrice * nights[i].Base / baseTotal : roomPrice / nights.Count, 2, MidpointRounding.AwayFromZero);
            assigned += price;
            result.Add((nights[i].Date, price));
        }
        return result;
    }

    /// <summary>
    /// Bağlama hataları (geçersiz tarih/sayı/enum değeri) KORUNUR — sessizce varsayılana düşmez. Yalnız mesaj misafirin
    /// diline çevrilir (çerçevenin İngilizce metni yerine).
    /// </summary>
    private void KeepBindingErrors()
    {
        foreach (var key in ModelState.Where(kv => kv.Value?.Errors.Count > 0).Select(kv => kv.Key).ToList())
        {
            ModelState.Remove(key);
            ModelState.AddModelError(key, _translator["validation.invalid_value"]);
        }
    }

    private async Task<IReadOnlyList<GuestLegalDocuments.Document>> LegalDocumentsAsync() =>
        _pages == null
            ? Array.Empty<GuestLegalDocuments.Document>()
            : await GuestLegalDocuments.LoadAsync(_pages, _settingService,
                await CardPaymentAvailableAsync() ? _payment?.Value.ActiveProvider : null, Lang);

    private static string TermsVersion(IReadOnlyList<GuestLegalDocuments.Document> documents) =>
        LegalConsent.Version(documents.Select(d => (d.Id, d.Content)));

    /// <summary>
    /// Kayıt ve fiyat dökümü için oda listesini kurar. Tek oda: form olduğu gibi. Çoklu oda: kişiler ve planlar misafirin oda
    /// oda seçiminden (RoomSelections; kapasiteye karşı doğrulanır), seçim yoksa GuestDistribution ile (öneriyle AYNI kural) ve
    /// tek planla; grup kimliği sunucuda üretilir, iptal koşulu grubun toplam kişisiyle seçilir.
    /// Ek hizmetler seçildiği odaya atanır; ek hizmet modülü kapalıysa seçim yok sayılır.
    /// </summary>
    private async Task<(List<ReservationCreateDto>? Bookings, bool IsGroup, Dictionary<string, string>? Error)> PrepareBookingsAsync(
        PublicReservationRequest form, ReservationCreateDto dto, string lang)
    {
        static Dictionary<string, string> Err(string key, string message) => new() { [key] = message };

        var extrasEnabled = await _moduleService.IsEnabledAsync(ModuleKeys.ExtraServices);
        List<SelectedExtraServiceDto> ExtrasFor(int roomId) => extrasEnabled ? form.ExtrasFor(roomId) : new();

        var roomIds = new List<int> { dto.RoomId }.Concat(dto.AdditionalRoomIds ?? new List<int>()).ToList();
        if (roomIds.Distinct().Count() != roomIds.Count || roomIds.Any(id => id <= 0))
            return (null, false, Err("", _translator["reservation.err.duplicate_room"]));
        // Seçilmemiş bir odaya ait hizmet seçimi sessizce başka odaya kaymaz; reddedilir.
        if (extrasEnabled && !form.ExtrasBelongToRooms(roomIds))
            return (null, false, Err("", _translator["reservation.err.room_not_found"]));

        // Oda oda seçim: her oda tam bir kez ve kişiler aranan toplamla aynı olmalı.
        var selections = (form.RoomSelections?.Values ?? Enumerable.Empty<PublicRoomSelection>()).Where(s => s != null).ToList();
        if (selections.Count > 0
            && (selections.Count != roomIds.Count || roomIds.Any(id => selections.Count(s => s.RoomId == id) != 1)
                || selections.Sum(s => s.GuestCount) != dto.GuestCount || selections.Sum(s => s.ChildCount) != Math.Max(0, dto.ChildCount)))
            return (null, roomIds.Count > 1, Err(nameof(dto.GuestCount), _translator["reservation.err.group_capacity"]));
        int? PlanFor(int roomId) => selections.Count == 0
            ? dto.RatePlanId
            : selections.First(s => s.RoomId == roomId).RatePlanId is > 0 and var plan ? plan : null;

        if (roomIds.Count == 1)
        {
            dto.RatePlanId = PlanFor(dto.RoomId);
            dto.SelectedExtraServices = ExtrasFor(dto.RoomId);
            return (new List<ReservationCreateDto> { dto }, false, null);
        }

        var allRooms = new List<RoomDetailDto>();
        foreach (var rid in roomIds)
        {
            var room = await _roomService.GetRoomDetailAsync(rid);
            if (room == null || !room.IsActive)
                return (null, true, Err("", _translator["validation.villa_not_found"]));
            allRooms.Add(room);
        }

        // Kişi dağıtımı öneriyle AYNI kuraldan (GuestDistribution). Dağıtılamıyorsa (kapasite ya da çocuk limiti yetmiyor,
        // oda sayısı kadar yetişkin yok) kayıt yapılmaz.
        // Misafir kendi dağıttıysa her oda en az bir yetişkin almalı ve kapasiteyi aşmamalı.
        List<(int GuestCount, int ChildCount)>? occupancy;
        if (selections.Count > 0)
        {
            occupancy = roomIds.Select(id => selections.First(s => s.RoomId == id)).Select(s => (s.GuestCount, s.ChildCount)).ToList();
            if (allRooms.Zip(occupancy).Any(p => p.Second.GuestCount < 1 || p.Second.GuestCount > p.First.Capacity
                                                 || p.Second.ChildCount < 0 || p.Second.ChildCount > p.First.MaxChildren))
                occupancy = null;
        }
        else
        {
            occupancy = GuestDistribution.Distribute(
                allRooms.Select(r => new DistributionRoom(r.Id, r.Capacity, r.BaseGuestCount, r.MaxChildren)).ToList(),
                dto.GuestCount, Math.Max(0, dto.ChildCount))?.Select(o => (o.GuestCount, o.ChildCount)).ToList();
        }
        if (occupancy == null)
            return (null, true, Err(nameof(dto.GuestCount), _translator["reservation.err.group_capacity"]));
        if ((dto.ChildAges?.Count ?? 0) != Math.Max(0, dto.ChildCount))
            return (null, true, Err(nameof(dto.ChildCount), _translator["reservation.err.child_ages_required"]));
        // Çocuk yaşları odalara formdaki sırayla, dağılımın çocuk sayısı kadar düşer.
        var childAgesByRoom = ChildPolicy.SplitAges(dto.ChildAges ?? new List<int>(), occupancy.Select(o => o.ChildCount).ToList());

        var groupId = ReservationGroupKey.Prefix + Guid.NewGuid().ToString("N")[..8].ToUpper();
        var allRoomNames = allRooms.Select(r => r.Name).ToList();
        var bookings = new List<ReservationCreateDto>();

        for (int i = 0; i < roomIds.Count; i++)
        {
            var otherNames = allRoomNames.Where((_, idx) => idx != i).ToList();
            var groupNote = lang == "ar"
                ? $"حجز مجموعة — {dto.GuestCount} أشخاص، مع {string.Join(" + ", otherNames)}"
                : lang == "en"
                ? $"Group booking — {dto.GuestCount} adults, {dto.ChildCount} children, with {string.Join(" + ", otherNames)}"
                : $"Grup rezervasyonu — {dto.GuestCount} yetişkin, {dto.ChildCount} çocuk, {string.Join(" + ", otherNames)} ile birlikte";

            var userNote = string.IsNullOrWhiteSpace(dto.Notes) ? "" : $" | {dto.Notes}";
            // Grup açıklaması kullanıcı notunu 1000 karakter sınırının dışına taşırmasın: sığmazsa oda adları çıkarılır.
            if (groupNote.Length + userNote.Length > NotesMaxLength)
                groupNote = GroupNoteShort(lang, dto.GuestCount, roomIds.Count);

            bookings.Add(new ReservationCreateDto
            {
                RoomId = roomIds[i],
                CheckInDate = dto.CheckInDate,
                CheckOutDate = dto.CheckOutDate,
                GuestName = dto.GuestName,
                GuestPhone = dto.GuestPhone,
                GuestEmail = dto.GuestEmail,
                PassportNumber = dto.PassportNumber,
                GuestCount = occupancy[i].GuestCount,
                ChildCount = occupancy[i].ChildCount,
                ChildAges = childAgesByRoom[i].ToList(),
                // İptal/ön ödeme koşulu grubun TOPLAM kişisiyle seçilir; ön ödeme tutarı bu odanın kişisiyle hesaplanır.
                PolicyGuestCount = dto.GuestCount,
                PaymentMethod = dto.PaymentMethod,
                Source = ReservationSources.Direct,
                Notes = groupNote + userNote,
                ExternalId = groupId,
                SelectedExtraServices = ExtrasFor(roomIds[i]),
                RatePlanId = PlanFor(roomIds[i]),
                TermsAcceptedAt = dto.TermsAcceptedAt,
                TermsVersion = dto.TermsVersion,
                TermsLanguage = dto.TermsLanguage
            });
        }

        return (bookings, true, null);
    }

    private Dictionary<string, string> BuildErrorDictionary()
    {
        var dict = new Dictionary<string, string>();
        foreach (var key in ModelState.Keys)
        {
            var fieldErrors = ModelState[key]?.Errors;
            if (fieldErrors != null && fieldErrors.Count > 0)
                dict[key] = fieldErrors[0].ErrorMessage;
        }
        return dict;
    }

    private string WithLangPrefix(string? url, string lang)
    {
        if (string.IsNullOrEmpty(url)) return url ?? "/";
        if (string.IsNullOrEmpty(lang) || lang == "tr") return url;
        return $"/{lang}{url}";
    }

    private static string Money(decimal amount) =>
        "₺" + MoneyFormat.Display(amount);

    // Gönderim kimliği önbelleği (tenant'a göre ayrık). İstek bağlamı yoksa (birim test) tekrar koruması atlanır.
    private TenantMemoryCache? Cache => HttpContext?.RequestServices?.GetService<TenantMemoryCache>();

    private static string? RequestKey(string? clientRequestId) =>
        string.IsNullOrWhiteSpace(clientRequestId) || clientRequestId.Length > 64 ? null : "booking_request_" + clientRequestId.Trim();

    // ===== CONFIRMATION =====
    // Requires the reservation's guest token (?t=) or a staff session; unknown id and wrong token both return 404.
    // Other rooms of a group booking are resolved server-side (same group key and same token), never from the URL.
    public async Task<IActionResult> Confirmation(int id, string? t = null)
    {
        var confirmation = await _reservationService.GetConfirmationAsync(id);
        if (confirmation == null || !GuestReservationAccess.CanView(User, confirmation.AccessToken, t)) return NotFound();
        GuestReservationAccess.ProtectResponse(Response);

        var settings = await _settingService.GetAllAsync();
        ViewBag.ReservationCodePrefix = settings.TryGetValue(ReservationCode.SettingKey, out var codePrefix)
            ? codePrefix : ReservationCode.DefaultPrefix;
        ViewBag.TimeoutCreditCard = settings.GetValueOrDefault("reservation_timeout_creditcard_minutes") ?? "30";
        ViewBag.TimeoutBankTransfer = settings.GetValueOrDefault("reservation_timeout_banktransfer_hours") ?? "2";
        ViewBag.TimeoutWesternUnion = settings.GetValueOrDefault("reservation_timeout_westernunion_hours") ?? "6";
        ViewBag.WhatsAppNumber = settings.GetValueOrDefault("whatsapp_number") ?? "";
        ViewBag.PaymentOnlineEnabled = await CardPaymentAvailableAsync();
        ViewBag.PdfConfirmationEnabled = await _moduleService.IsEnabledAsync(ModuleKeys.PdfConfirmation);
        SetOfflinePaymentDetails(settings);

        var allConfirmations = new List<ReservationConfirmDto> { confirmation };
        if (confirmation.GroupKey != null)
            allConfirmations.AddRange((await _reservationService.GetGroupConfirmationsAsync(confirmation.GroupKey))
                .Where(c => c.ReservationId != id && GuestAccessTokens.Matches(confirmation.AccessToken, c.AccessToken)));

        ViewBag.AllConfirmations = allConfirmations;
        ViewBag.IsMultiRoom = allConfirmations.Count > 1;
        ViewBag.TotalPrice = allConfirmations.Sum(c => c.TotalPrice);

        // Kapora (Heritage PrepaymentDeposit, satış 5b): online ödeme açıkken ve hiç ödeme alınmamış beklemedeki
        // rezervasyonda, dondurulan ön ödeme ile kesinleştirme seçeneği. Grupta odaların ön ödemeleri toplanır.
        decimal depositAmount = 0;
        if ((bool)ViewBag.PaymentOnlineEnabled)
            depositAmount = PrepaymentDeposit.For(allConfirmations
                .Select(c => new PrepaymentDeposit.Row(c.StatusRaw == "Pending", c.PaidAmount, c.TotalPrice, c.PrepaymentAmount))
                .ToList());
        ViewBag.DepositAmount = depositAmount;
        // B4: ön ödemenin altında kısmi ödeme alınmış beklemedeki rezervasyon — misafire kalan ön ödeme gösterilir.
        ViewBag.DepositShortfall = PrepaymentDeposit.Shortfall(allConfirmations
            .Select(c => new PrepaymentDeposit.Row(c.StatusRaw == "Pending", c.PaidAmount, c.TotalPrice, c.PrepaymentAmount))
            .ToList());
        // Gece sayısı yalnız odaların ön ödeme gecesi aynıysa yazılır; farklıysa (ör. biri 1 gece, biri iade edilmez = tamamı)
        // düğme yalnız tutarı söyler (fiyat testi H2: "2 gece (₺8.008)" yanıltıcıydı).
        var depositNights = allConfirmations.Select(c => c.PrepaymentNights).Distinct().ToList();
        ViewBag.DepositNights = depositAmount > 0 && depositNights.Count == 1 ? depositNights[0] : 0;

        // Kartla ödeme alınamadıysa sayfa "rezervasyonunuz alındı" demez; süre aşımı oluşturulma anından sayılır.
        var ccMinutes = int.TryParse(settings.GetValueOrDefault("reservation_timeout_creditcard_minutes"), out var ccMin) && ccMin > 0 ? ccMin : 30;
        var deadlineUtc = DateTime.SpecifyKind(confirmation.CreatedAt, DateTimeKind.Utc).AddMinutes(ccMinutes);
        var tenant = HttpContext?.RequestServices?.GetService<ITenantContext>();
        var timeZone = TenantTimeZone.Resolve(tenant?.IsResolved == true ? tenant.Tenant.TimeZoneId : null);
        ViewBag.CardPaymentDeadline = deadlineUtc > DateTime.UtcNow
            ? TimeZoneInfo.ConvertTimeFromUtc(deadlineUtc, timeZone)
            : (DateTime?)null;
        // Koşul onayının anı otelin saat diliminde (Heritage sunucu yerel saatini basar).
        ViewBag.TermsAcceptedLocal = confirmation.TermsAcceptedAt is { } accepted
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(accepted, DateTimeKind.Utc), timeZone)
            : (DateTime?)null;
        // Giriş/çıkış saati otel genelinde tek ayar (Heritage StayPolicy; PDF ve e-postayla aynı biçim).
        ViewBag.StayPolicy = StayPolicy.FromSettings(settings);

        return View(confirmation);
    }

    // ===== PDF =====
    [HttpGet]
    [RequireModule(ModuleKeys.PdfConfirmation)]
    public async Task<IActionResult> ConfirmationPdf(int id, string? t = null)
    {
        var token = await _reservationService.GetGuestAccessTokenAsync(id);
        if (!GuestReservationAccess.CanView(User, token, t)) return NotFound();
        GuestReservationAccess.ProtectResponse(Response);
        var pdfBytes = await _pdfService.GenerateConfirmationPdfAsync(id, Lang);
        if (pdfBytes == null) return NotFound();
        return File(pdfBytes, "application/pdf", $"Rezervasyon-{id:D5}.pdf");
    }

    // ===== ODA MÜSAİTLİĞİ + HİZMETLER + KOŞUL =====
    // Sihirbaz oda seçilince her odanın GÜNCEL müsaitliğini, ek hizmetlerini ve (tek odada) koşulunu buradan alır.
    [HttpGet]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> CheckAvailability(
    int roomId,
    DateTime checkIn,
    DateTime checkOut,
    int guestCount = 1,
    int childCount = 0,
    List<int>? childAges = null,
    string? lang = null)
    {
        // Tarihler kayıtla aynı biçimde gün başına indirilir; okunamayan değer geçersiz tarih döner.
        checkIn = checkIn.Date;
        checkOut = checkOut.Date;
        if (!ModelState.IsValid || checkIn >= checkOut || checkIn < DateTime.Today)
            return Json(new { available = false, message = _translator["validation.invalid_dates"] });

        var available = await _reservationService.IsRoomAvailableAsync(roomId, checkIn, checkOut);
        var room = await _roomService.GetRoomDetailAsync(roomId);

        if (room == null || !room.IsActive)
            return Json(new { available = false, message = _translator["validation.villa_not_found"] });

        var policy = ChildPolicy.FromSettings(await _settingService.GetAllAsync());
        if (guestCount < 1 || childCount < 0 || guestCount > room.Capacity || childCount > room.MaxChildren
            || policy.ValidateAgesTr(childAges, childCount) != null)
            return Json(new { available = false, message = _translator["validation.invalid_occupancy"] });

        // Kalış kuralları (Heritage): satışı durdurulan gece, giriş/çıkış kapalı gün, en az/en çok gece; kayıt da aynı kuralla
        // reddeder (ReservationService).
        if (available && _stayRules != null && await _stayRules.CheckAsync(roomId, checkIn, checkOut) is { Ok: false } stayCheck)
            return Json(new
            {
                available = false,
                minNights = stayCheck.Shortfall,
                maxNights = stayCheck.Excess,
                arrivalClosed = stayCheck.ArrivalClosed,
                departureClosed = stayCheck.DepartureClosed,
                stopSell = stayCheck.StopSell,
                message = StayRules.GuestError(stayCheck, room.Name, Text)
            });

        int nights = (checkOut - checkIn).Days;

        decimal roomTotal = await _pricingService.CalculateTotalPriceAsync(roomId, checkIn, checkOut, guestCount);
        decimal childFee = policy.Fee(childAges, room.ExtraGuestPrice, nights);
        decimal total = roomTotal + childFee;
        decimal avgPerNight = nights > 0 ? Math.Round(total / nights, 0) : 0;

        decimal baseTotal = await _pricingService.CalculateTotalPriceAsync(roomId, checkIn, checkOut, room.BaseGuestCount);
        decimal extraGuestFee = Math.Max(0, total - baseTotal);

        var extraServicesEnabled = await _moduleService.IsEnabledAsync(ModuleKeys.ExtraServices);
        var extraServices = extraServicesEnabled
            ? await _extraServiceService.GetActiveByRoomIdAsync(roomId)
            : new List<RoomExtraServiceDto>();

        // İptal/ön ödeme koşulu (Heritage): tarih ve kişi sayısına bağlı olduğu için özetle aynı istekte döner
        // (ayrı bir herkese açık uç nokta açmamak için). Kayıtta aynı hesapla dondurulur.
        object? cancellationPolicy = null;
        if (_cancellationPolicyService != null)
            cancellationPolicy = PolicyBlock(await _cancellationPolicyService.ResolveAsync(checkIn, guestCount, checkOut, roomId,
                childAges: childAges));

        return Json(new
        {
            available,
            cancellationPolicy,
            message = available
                ? _translator["reservation.js_available"]
                : _translator["reservation.js_unavailable"],

            nights,
            pricePerNight = avgPerNight,
            totalPrice = total,
            extraGuestFee,
            childFee,
            roomName = room.Name,
            hasSeasonal = (nights > 0 ? roomTotal / nights : 0) != room.BasePrice,
            capacity = room.Capacity,

            extraServices = extraServices.Select(es =>
            {
                var translation = PickExtraServiceTranslation(es.Translations, lang ?? Lang);

                return new
                {
                    id = es.ExtraServiceId,
                    name = translation?.Name ?? es.ExtraServiceName,
                    description = translation?.Description ?? es.Description,
                    iconClass = es.IconClass,
                    pricingType = (int)es.PricingType,
                    price = es.Price,
                    // Bu konaklamaya eklenen tutar: kayıttaki AYNI hesap (ExtraServicePrice.StayAmount, yetişkin × gece).
                    stayAmount = ExtraServicePrice.StayAmount(es.PricingType, es.Price, guestCount, nights)
                };
            })
        });
    }

    private object PolicyBlock(ResolvedCancellationPolicyDto policy, ActiveRatePlan? plan = null) => new
    {
        name = plan?.NonRefundable == true ? plan.DisplayName : policy.PolicyName,
        displayName = plan?.NonRefundable == true ? plan.DisplayName : policy.DisplayName,
        isGroup = policy.IsGroup,
        nonRefundable = plan?.NonRefundable == true,
        freeUntil = plan?.NonRefundable == true ? null : policy.FreeCancellationUntil.ToString("yyyy-MM-dd"),
        alreadyPassed = policy.FreeCancellationAlreadyPassed,
        prepaymentNights = policy.EffectivePrepaymentNights,
        prepaymentAmount = policy.PrepaymentAmount,
        text = _cancellationPolicyService!.BuildSummaryText(policy, plan)
    };

    // Çeviri varsa o; anahtar henüz eklenmemişse Türkçe yedek.
    private string Text(string key, string turkish)
    {
        var value = _translator[key];
        return string.IsNullOrWhiteSpace(value) || value == key || value == $"[{key}]" ? turkish : value;
    }

    // ===== SİHİRBAZ: ODA ARAMA (Heritage) =====
    // Herkese açık uç nokta; üç sınır isteği bağlar: girdi tavanı, aday/derinlik sınırı (RoomCombinationPlanner) ve istek
    // başına fiyat önbelleği. Fiyat bilgi amaçlıdır — seçimden sonra toplam her zaman Quote'tan gelir.
    private const int MaxMultiRoomCombinations = 25;    // misafire gösterilen seçenek sayısı

    /// <summary>
    /// Aramadaki çocuk yaşları ("3,8"). Verilmediyse <paramref name="ages"/> null ve çocuk sayısı olduğu gibi; verildiyse
    /// çocuk sayısı yaş sayısıdır. Okunamayan değer ya da 12'den fazla çocuk → false.
    /// </summary>
    private static bool TryReadSearchAges(string? raw, ref int childCount, out IReadOnlyList<int>? ages)
    {
        ages = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        ages = ChildPolicy.ParseAges(raw);
        if (ages == null || ages.Count > MaxBookingGuests) return false;
        childCount = ages.Count;
        return true;
    }

    // MinNights / MaxNights / ArrivalClosed / DepartureClosed: oda müsait ama kalış kuralına uymuyor (kart görünür, seçilemez).
    // Satışı durdurulan gecesi olan oda müsait sayılmaz (listede yok; kayıt da reddeder).
    private sealed record SearchSingle(RoomListDto Room, decimal TotalPrice, decimal ExtraGuestFee, int? MinNights = null,
        bool ArrivalClosed = false, bool DepartureClosed = false, decimal ChildFee = 0, int? MaxNights = null);
    private sealed record SearchComboRoom(RoomListDto Room, int GuestCount, int ChildCount, decimal TotalPrice, decimal ExtraGuestFee, string? Thumb, decimal ChildFee = 0);
    private sealed record SearchCombo(IReadOnlyList<SearchComboRoom> Rooms, int TotalCapacity, decimal TotalPrice);
    // Partials: müsait ama aranan kişiyi tek başına almayan odalar; misafir başka odayla birlikte seçebilir.
    private sealed record RoomSearch(List<SearchSingle> Singles, List<SearchCombo> Combinations, ResolvedCancellationPolicyDto? Policy, List<SearchSingle> Partials);

    private async Task<RoomSearch> SearchRoomsCoreAsync(DateTime checkIn, DateTime checkOut, int guestCount, int childCount, string? langCode,
        IReadOnlyList<int>? childAges)
    {
        // Yaşlar verildiyse fiyatlara çocuk ücreti eklenir (kayıtla aynı ChildPolicy.Fee).
        var childPolicy = ChildPolicy.FromSettings(await _settingService.GetAllAsync());
        var nights = (checkOut - checkIn).Days;
        decimal ChildFee(RoomListDto room, IReadOnlyList<int>? ages) =>
            ages is { Count: > 0 } ? childPolicy.Fee(ages, room.ExtraGuestPrice, nights) : 0;

        // Fiyat hesabı istek başına belleğe alınır: (oda, kişi) çifti başına bir kez.
        var priceCache = new Dictionary<(int RoomId, int Guests), decimal>();
        async Task<decimal> PriceAsync(int roomId, int guests)
        {
            if (priceCache.TryGetValue((roomId, guests), out var cached)) return cached;
            var value = await _pricingService.CalculateTotalPriceAsync(roomId, checkIn, checkOut, guests);
            priceCache[(roomId, guests)] = value;
            return value;
        }

        var allRooms = (await _roomService.GetAllActiveRoomsAsync(langCode)).ToList();
        var availableRooms = new List<(RoomListDto Room, decimal TotalPrice, decimal ExtraGuestFee)>();
        // Müsait ama kalış kuralına uymayan odalar kombinasyona girmez, tek oda listesinde notla görünür.
        var stayChecks = _stayRules == null ? (IReadOnlyDictionary<int, StayRuleCheck>)new Dictionary<int, StayRuleCheck>()
            : await _stayRules.CheckAsync(allRooms.Select(r => r.Id).ToList(), checkIn, checkOut);
        var shortStayRooms = new List<(RoomListDto Room, decimal TotalPrice, decimal ExtraGuestFee, StayRuleCheck Check)>();

        foreach (var room in allRooms)
        {
            if (await _reservationService.IsRoomAvailableAsync(room.Id, checkIn, checkOut))
            {
                // Satışı durdurulan gece: oda bu tarihler için müsait değil (bloke gibi listelenmez, kombinasyona girmez).
                if (stayChecks.TryGetValue(room.Id, out var stayCheck) && stayCheck.StopSell) continue;
                var effectiveGuest = Math.Min(guestCount, room.Capacity);
                var total = await PriceAsync(room.Id, effectiveGuest);
                var baseTotal = await PriceAsync(room.Id, room.BaseGuestCount);
                if (stayCheck is { Ok: false })
                    shortStayRooms.Add((room, total, Math.Max(0, total - baseTotal), stayCheck));
                else
                    availableRooms.Add((room, total, Math.Max(0, total - baseTotal)));
            }
        }

        // Tek oda: hem yetişkin kapasitesi hem çocuk limiti yeterli olmalı.
        var singles = availableRooms
            .Where(r => r.Room.Capacity >= guestCount && r.Room.MaxChildren >= childCount)
            .Select(r => new SearchSingle(r.Room, r.TotalPrice + ChildFee(r.Room, childAges), r.ExtraGuestFee,
                ChildFee: ChildFee(r.Room, childAges)))
            .Concat(shortStayRooms
                .Where(r => r.Room.Capacity >= guestCount && r.Room.MaxChildren >= childCount)
                .Select(r => new SearchSingle(r.Room, r.TotalPrice + ChildFee(r.Room, childAges), r.ExtraGuestFee,
                    r.Check.Shortfall, r.Check.ArrivalClosed, r.Check.DepartureClosed, ChildFee(r.Room, childAges), r.Check.Excess)))
            .ToList();

        var planRooms = availableRooms
            .Select(r => new CombinationRoom(r.Room.Id, r.Room.Capacity, r.Room.BaseGuestCount, r.Room.MaxChildren))
            .ToList();
        var plans = RoomCombinationPlanner.Plan(planRooms, guestCount, childCount);

        var priced = new List<SearchCombo>();
        foreach (var plan in plans)
        {
            var planned = plan.Rooms.Select(pr => availableRooms.First(r => r.Room.Id == pr.RoomId).Room).ToList();
            // Çocuklar kayıttaki AYNI kuralla dağıtılır (PrepareBookingsAsync → GuestDistribution); oda sırası formun
            // göndereceği sırayla aynıdır.
            var occupancy = GuestDistribution.Distribute(
                planned.Select(r => new DistributionRoom(r.Id, r.Capacity, r.BaseGuestCount, r.MaxChildren)).ToList(),
                guestCount, childCount);
            var agesByRoom = childAges is { Count: > 0 } && occupancy != null && childAges.Count == childCount
                ? ChildPolicy.SplitAges(childAges, occupancy.Select(o => o.ChildCount).ToList())
                : null;

            var comboRooms = new List<SearchComboRoom>();
            decimal comboTotal = 0;
            for (var i = 0; i < plan.Rooms.Count; i++)
            {
                var room = planned[i];
                var roomOnly = await PriceAsync(room.Id, plan.Rooms[i].GuestCount);
                var childFee = ChildFee(room, agesByRoom?[i]);
                var price = roomOnly + childFee;
                var basePrice = await PriceAsync(room.Id, room.BaseGuestCount);
                comboTotal += price;
                var cover = CoverImagePath(room);
                comboRooms.Add(new SearchComboRoom(room, plan.Rooms[i].GuestCount, occupancy?[i].ChildCount ?? 0,
                    price, Math.Max(0, roomOnly - basePrice), string.IsNullOrWhiteSpace(cover) ? null : MediaUrl.Image(cover, 240, 180), childFee));
            }

            priced.Add(new SearchCombo(comboRooms, plan.TotalCapacity, comboTotal));
        }

        // Misafire en ucuzdan başlayan, sınırlı sayıda seçenek gösterilir.
        var combinations = priced.OrderBy(p => p.TotalPrice).Take(MaxMultiRoomCombinations).ToList();

        // Çok odalı akış CheckAvailability'yi koşul için çağırmadığından koşul özeti bu yanıtta; oda seçilmediğinden ön
        // ödeme TUTARI yok, gece sayısı ve iptal koşulu var.
        var policy = _cancellationPolicyService == null ? null
            : await _cancellationPolicyService.ResolveAsync(checkIn, guestCount, checkOut);

        var partials = availableRooms
            .Where(r => r.Room.Capacity < guestCount || r.Room.MaxChildren < childCount)
            .Select(r => new SearchSingle(r.Room, r.TotalPrice, r.ExtraGuestFee))
            .ToList();

        return new RoomSearch(singles, combinations, policy, partials);
    }

    private static string? CoverImagePath(RoomListDto r) =>
        (r.Images?.Where(i => !i.IsVideo).OrderByDescending(i => i.IsCover).ThenBy(i => i.DisplayOrder).FirstOrDefault())?.FilePath
        ?? r.ImageUrl;

    // "status" genel sonuç ("ok" | "none" | "invalid"), tek oda ve kombinasyon listeleri ayrı ayrı; kart için gereken oda
    // bilgileri (yalnız kayıtlı alanlar) ve dilin oda adları.
    [HttpGet]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> SearchRooms(DateTime checkIn, DateTime checkOut, int guestCount, int childCount = 0, string? childAges = null)
    {
        checkIn = checkIn.Date;
        checkOut = checkOut.Date;
        var settings = await _settingService.GetAllAsync();
        if (!ModelState.IsValid || !TryReadSearchAges(childAges, ref childCount, out var ages) || checkIn >= checkOut
            || checkIn < DateTime.Today || checkIn > DateTime.Today.AddYears(2)
            || guestCount < 1 || guestCount > MaxBookingGuests || childCount < 0 || childCount > GetMaximumChildCount(settings)
            || (ages != null && ChildPolicy.FromSettings(settings).ValidateAgesTr(ages, childCount) != null))
            return Json(new { status = "invalid", error = _translator["validation.invalid_dates"] });

        var search = await SearchRoomsCoreAsync(checkIn, checkOut, guestCount, childCount, Lang, ages);
        var nights = (checkOut - checkIn).Days;
        // "Vergiler dahil" oda başına değil, site geneli vergi ayarından.
        var taxesIncluded = TaxPolicy.FromSettings(settings).Active;

        // Aktif fiyat planları; her kartta plan başına toplam (kayıttaki RatePlanPricing hesabıyla aynı).
        var plans = _ratePlans == null ? new List<ActiveRatePlan>() : await _ratePlans.GetActiveAsync();
        // Pansiyon (docs/RATE_PLAN_BOARD_TYPES.md §6): Standart'ın tipi odanın kahvaltı kutusundan; planla aynı öğünün
        // pahalı kopyası o odada sunulmaz (sunucu da reddeder). Çoklu odada plan, odalardan birinde gizliyse sunulmaz.
        IEnumerable<ActiveRatePlan> PlansFor(IEnumerable<bool> roomBreakfast) => RatePlanOffers.ForRooms(plans, roomBreakfast);
        object PlanPrices(IEnumerable<(decimal Total, decimal ChildFee, bool Breakfast)> rooms)
        {
            var list = rooms.ToList();
            return PlansFor(list.Select(r => r.Breakfast)).Select(p => new
            {
                id = p.Id,
                total = list.Sum(r => RatePlanPricing.Stay(r.Total - r.ChildFee, r.ChildFee, p.AdjustmentPercent))
            }).ToList();
        }
        string BoardName(BoardType b) => _translator[BoardTypes.NameKey(b)];
        // "Kahvaltı dahil" etiketi yalnız odanın bütün seçenekleri kahvaltılıysa; filtre en az bir seçenek yeter.
        IEnumerable<BoardType> OfferedBoards(bool breakfast) =>
            RatePlanOffers.OfferedBoards(plans, breakfast);

        object Amenities(RoomListDto r) => RoomGrouping.Amenities(r)
            .Select(a => new { key = a.IconClass + "|" + a.Name, icon = a.IconClass, name = a.Name })
            .ToList();

        object RoomCard(SearchSingle s) => new
        {
            id = s.Room.Id,
            name = s.Room.Name,
            bookingName = !string.IsNullOrWhiteSpace(s.Room.RoomCode) && !s.Room.Name.Contains(s.Room.RoomCode, StringComparison.OrdinalIgnoreCase)
                ? $"{s.Room.Name} · {s.Room.RoomCode}" : s.Room.Name,
            capacityLabel = RoomGrouping.CapacityLabel(_translator, s.Room),
            facts = RoomGrouping.Facts(s.Room),
            typeName = s.Room.RoomTypeName, // oda tipi; tipsiz odada null
            capacity = s.Room.Capacity,
            maxChildren = s.Room.MaxChildren,
            areaSqm = s.Room.AreaSqm,
            bedLayout = string.IsNullOrWhiteSpace(s.Room.BedLayout) ? null : s.Room.BedLayout,
            viewDescription = string.IsNullOrWhiteSpace(s.Room.ViewDescription) ? null : s.Room.ViewDescription,
            includesBreakfast = OfferedBoards(s.Room.PriceIncludesBreakfast).All(BoardTypes.IncludesBreakfast),
            breakfastOption = OfferedBoards(s.Room.PriceIncludesBreakfast).Any(BoardTypes.IncludesBreakfast),
            standardBoard = BoardTypes.Code(BoardTypes.Standard(s.Room.PriceIncludesBreakfast)),
            standardBoardName = BoardName(BoardTypes.Standard(s.Room.PriceIncludesBreakfast)),
            includesTaxes = taxesIncluded,
            amenities = Amenities(s.Room),
            image = CardImage(s.Room),
            imageCount = s.Room.Images?.Count(i => !i.IsVideo) ?? 0,
            totalPrice = s.TotalPrice,
            averageNightly = nights > 0 ? Math.Round(s.TotalPrice / nights, 0) : s.TotalPrice,
            extraGuestFee = s.ExtraGuestFee,
            // Değer varsa oda bu konaklama için seçilemez; kart not gösterir.
            minNights = s.MinNights,
            maxNights = s.MaxNights,
            arrivalClosed = s.ArrivalClosed,
            departureClosed = s.DepartureClosed,
            planPrices = PlanPrices(new[] { (s.TotalPrice, s.ChildFee, s.Room.PriceIncludesBreakfast) })
        };

        // İptal kuralı ve fiyat planları arama için ortak. İlk gecelerin ön ödeme tutarı ise odaya göre değişebilir.
        var candidates = search.Singles.Concat(search.Partials)
            .Where(s => s.MinNights == null && s.MaxNights == null && !s.ArrivalClosed && !s.DepartureClosed)
            .ToList();
        var deposits = new Dictionary<int, decimal>();
        if (search.Policy?.EffectivePrepaymentNights is > 0 && search.Policy.EffectivePrepaymentNights < nights)
        {
            var depositEnd = checkIn.AddDays(search.Policy.EffectivePrepaymentNights);
            foreach (var candidate in candidates.GroupBy(s => s.Room.RoomTypeId)
                         .Where(group => group.Key.HasValue && group.Count() > 1).SelectMany(group => group))
            {
                deposits[candidate.Room.Id] = await _pricingService.CalculateTotalPriceAsync(candidate.Room.Id,
                    checkIn, depositEnd, Math.Min(guestCount, candidate.Room.Capacity));
            }
        }

        var roomGroups = RoomGrouping.Group(candidates, s => s.Room,
            s => (s.TotalPrice, s.ExtraGuestFee, s.ChildFee, Deposit: deposits.GetValueOrDefault(s.Room.Id)))
            .Where(group => group.Count > 1)
            .Select(group => new
            {
                ids = group.Select(s => s.Room.Id),
                name = RoomGrouping.DisplayName(group[0].Room, group.Count)
            });

        return Json(new
        {
            status = search.Singles.Count > 0 || search.Combinations.Count > 0 ? "ok" : "none",
            maxRooms = MaxRoomsPerBooking,
            checkIn = checkIn.ToString("yyyy-MM-dd"),
            checkOut = checkOut.ToString("yyyy-MM-dd"),
            nights,
            guestCount,
            childCount,
            singleRooms = search.Singles.Select(RoomCard),
            partialRooms = search.Partials.Select(RoomCard),
            roomGroups,
            combinations = search.Combinations.Select(c => new
            {
                totalPrice = c.TotalPrice,
                totalCapacity = c.TotalCapacity,
                planPrices = PlanPrices(c.Rooms.Select(cr => (cr.TotalPrice, cr.ChildFee, cr.Room.PriceIncludesBreakfast))),
                rooms = c.Rooms.Select(cr => new
                {
                    id = cr.Room.Id,
                    name = cr.Room.Name,
                    capacity = cr.Room.Capacity,
                    guestCount = cr.GuestCount,
                    childCount = cr.ChildCount,
                    totalPrice = cr.TotalPrice,
                    extraGuestFee = cr.ExtraGuestFee,
                    includesBreakfast = cr.Room.PriceIncludesBreakfast,
                    includesTaxes = taxesIncluded,
                    image = cr.Thumb
                })
            }),
            cancellationPolicy = search.Policy == null ? null : PolicyBlock(search.Policy),
            standardPlanName = _translator["rateplan.standard"],
            ratePlans = plans.Select(p => new
            {
                id = p.Id,
                name = p.DisplayName,
                nonRefundable = p.NonRefundable,
                adjustmentPercent = p.AdjustmentPercent,
                // Tipi boş plan ("Standart'la aynı") kartın standardBoard'unu alır.
                board = p.Board is { } b ? BoardTypes.Code(b) : null,
                boardName = p.Board is { } bn ? BoardName(bn) : null,
                note = p.IncludesNote
            }),
            boardNames = BoardTypes.All.ToDictionary(BoardTypes.Code, BoardName),
            boardDescriptions = BoardTypes.All.ToDictionary(BoardTypes.Code, b => _translator[BoardTypes.DescriptionKey(b)])
        });
    }

    // Oda penceresindeki "Kahvaltı dahil": arama kartıyla aynı kural — odada sunulan bütün seçenekler kahvaltılı.
    private async Task<bool> AllOptionsIncludeBreakfastAsync(bool roomBreakfast)
    {
        var plans = _ratePlans == null ? new List<ActiveRatePlan>() : await _ratePlans.GetActiveAsync();
        return RatePlanOffers.OfferedBoards(plans, roomBreakfast).All(BoardTypes.IncludesBreakfast);
    }

    private static object? CardImage(RoomListDto r)
    {
        var path = CoverImagePath(r);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var alt = r.Images?.FirstOrDefault(i => i.FilePath == path)?.AltText;
        return new
        {
            src = MediaUrl.Image(path, 480, 360),
            srcset = $"{MediaUrl.Image(path, 480, 360)} 480w, {MediaUrl.Image(path, 640, 480)} 640w",
            alt = string.IsNullOrWhiteSpace(alt) ? r.Name : alt
        };
    }

    // ===== SİHİRBAZ: ODA AYRINTISI (Heritage) =====
    // Formdan çıkmadan açılan oda penceresi. Yalnız kayıtlı alanlar döner; rezervasyon listesi bilerek dışarıda bırakılır.
    [HttpGet]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> RoomInfo(int id)
    {
        var room = await _roomService.GetRoomDetailAsync(id, Lang);
        if (room == null || !room.IsActive) return NotFound();
        // Giriş/çıkış saati, evcil hayvan, sigara site genelinde tek ayar.
        var settings = await _settingService.GetAllAsync();
        var stay = StayPolicy.FromSettings(settings);

        var images = room.Images.Where(i => !i.IsVideo)
            .OrderByDescending(i => i.IsCover).ThenBy(i => i.DisplayOrder)
            .Select(i => new
            {
                src = MediaUrl.Image(i.FilePath, 960, 640),
                // Tam ekran görüntüleyici (room-gallery.js) büyük boyutu kullanır; oda sayfasıyla aynı ölçü.
                full = MediaUrl.Image(i.FilePath, 1920, 1200),
                thumb = MediaUrl.Image(i.FilePath, 240, 180),
                alt = string.IsNullOrWhiteSpace(i.AltText) ? room.Name : i.AltText
            })
            .ToList();

        return Json(new
        {
            id = room.Id,
            name = room.Name,
            description = string.IsNullOrWhiteSpace(room.Description) ? null : room.Description,
            capacity = room.Capacity,
            maxChildren = room.MaxChildren,
            areaSqm = room.AreaSqm,
            bedLayout = string.IsNullOrWhiteSpace(room.BedLayout) ? null : room.BedLayout,
            viewDescription = string.IsNullOrWhiteSpace(room.ViewDescription) ? null : room.ViewDescription,
            petsAllowed = stay.PetsAllowed,
            smokingAllowed = stay.SmokingAllowed,
            includesBreakfast = await AllOptionsIncludeBreakfastAsync(room.PriceIncludesBreakfast),
            includesTaxes = TaxPolicy.FromSettings(settings).Active,
            checkInTime = stay.CheckInText,
            checkOutTime = stay.CheckOutText,
            amenities = room.Amenities.Where(a => !string.IsNullOrWhiteSpace(a.Name)).Select(a => new { icon = a.IconClass, name = a.Name }),
            features = room.Features.Where(f => !string.IsNullOrWhiteSpace(f.Name)).Select(f => new { icon = f.IconClass, name = f.Name, quantity = f.Quantity }),
            images
        });
    }

    // ===== SİHİRBAZ: ODA × GÜN MÜSAİTLİK (Heritage) =====
    // Tek istekte en fazla 31 gece × tüm aktif odalar. Durum metinle döner (müsait/dolu/kapalı); fiyat, istenen kişi sayısı
    // odanın kapasitesine kırpılarak "kaç kişilik" olduğu belirtilir. Kişisel bilgi, rezervasyon kimliği ya da kaynak YOK.
    [HttpGet]
    [EnableRateLimiting("availabilityByIp")]
    public async Task<IActionResult> AvailabilityGrid(DateTime from, int days = 14, int guests = 2)
    {
        from = from.Date;
        if (!ModelState.IsValid || from < DateTime.Today.AddDays(-1) || from > DateTime.Today.AddYears(2))
            return Json(new { error = true });

        days = Math.Clamp(days, 1, CalendarService.MaxGridDays);
        guests = Math.Clamp(guests, 1, MaxBookingGuests);
        var grid = await _calendarService.GetPublicAvailabilityGridAsync(from, days, Lang);

        return Json(new
        {
            from = grid.From.ToString("yyyy-MM-dd"),
            days = grid.Days,
            rooms = grid.Rooms.Select(r =>
            {
                var priceGuests = Math.Min(guests, r.Capacity);
                var extraPerNight = Math.Max(0, priceGuests - r.BaseGuestCount) * r.ExtraGuestPrice;
                return new
                {
                    id = r.RoomId,
                    name = r.Name,
                    capacity = r.Capacity,
                    priceGuests,
                    fitsGuests = r.Capacity >= guests,
                    nights = r.Nights.Select(n => new
                    {
                        date = n.Date.ToString("yyyy-MM-dd"),
                        status = n.Status,
                        // RoomPricingService.CalculateTotalPriceAsync ile aynı: gece fiyatı + ek kişi ücreti.
                        price = n.Status == AvailabilityNightStatus.Available ? n.BasePrice + extraPerNight : (decimal?)null
                    })
                };
            })
        });
    }

    // ===== SİHİRBAZ: YASAL METİNLER (Heritage) =====
    // Koşul penceresinin içeriği ve sürümü birlikte döner: koşullar form açıkken değişirse (Create → TermsChanged) sihirbaz
    // yeni metni buradan alıp gösterir; misafir yeni metni görmeden onay kaydedilmez.
    [HttpGet]
    [EnableRateLimiting("reservationCheckByIp")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public async Task<IActionResult> LegalTexts()
    {
        var lang = Lang;
        var docs = await LegalDocumentsAsync();
        return Json(new
        {
            termsVersion = TermsVersion(docs),
            documents = docs.Select(d => new
            {
                id = d.Id,
                title = d.Title,
                url = WithLangPrefix(d.Path, lang),
                html = SimpleMarkup.ToHtml(d.Content),
                onlyTurkishNote = d.OnlyTurkish ? _translator["legal.only_turkish_note"] : null
            })
        });
    }

    // ===== VALIDATION =====
    // Uzunluk sınırları veritabanı kolonlarıyla aynı.
    private const int GuestNameMaxLength = 150;
    private const int GuestPhoneMaxLength = 20;
    private const int GuestEmailMaxLength = 150;
    private const int PassportMaxLength = 30;
    private const int NotesMaxLength = 1000;
    private const int MaxRoomsPerBooking = RoomCombinationPlanner.DefaultMaxRoomsPerCombination;
    internal const int MaxBookingGuests = 12; // sihirbazın ve SearchRooms'un tavanı

    private static string GroupNoteShort(string lang, int guestCount, int roomCount) => lang switch
    {
        "ar" => $"حجز مجموعة — {guestCount} أشخاص، {roomCount} غرف",
        "en" => $"Group booking — {guestCount} guests, {roomCount} rooms",
        _ => $"Grup rezervasyonu — {guestCount} kişi, {roomCount} oda"
    };

    private void ValidateReservation(ReservationCreateDto dto, IReadOnlyDictionary<string, string?> settings, string? identityType)
    {
        if (dto.RoomId <= 0)
            ModelState.AddModelError(nameof(dto.RoomId), _translator["validation.select_villa"]);

        void MaxLength(string key, string? value, int max)
        {
            if (value != null && value.Length > max)
                ModelState.AddModelError(key, string.Format(_translator["validation.max_length"], max));
        }
        MaxLength(nameof(dto.GuestName), dto.GuestName, GuestNameMaxLength);
        MaxLength(nameof(dto.GuestPhone), dto.GuestPhone, GuestPhoneMaxLength);
        MaxLength(nameof(dto.GuestEmail), dto.GuestEmail, GuestEmailMaxLength);
        MaxLength(nameof(dto.PassportNumber), dto.PassportNumber, PassportMaxLength);
        MaxLength(nameof(dto.Notes), dto.Notes, NotesMaxLength);

        // Oda listesi: yinelenen oda yok, en fazla MaxRoomsPerBooking oda.
        var roomIds = new List<int> { dto.RoomId }.Concat(dto.AdditionalRoomIds ?? new List<int>()).ToList();
        if (roomIds.Distinct().Count() != roomIds.Count || roomIds.Any(id => id <= 0))
            ModelState.AddModelError(nameof(dto.RoomId), _translator["reservation.err.duplicate_room"]);
        if (roomIds.Count > MaxRoomsPerBooking)
            ModelState.AddModelError(nameof(dto.RoomId), string.Format(_translator["reservation.err.too_many_rooms"], MaxRoomsPerBooking));

        // Grup notu: kısa grup açıklamasıyla birlikte de 1000 karakteri aşmamalı.
        if (roomIds.Count > 1 && dto.Notes != null)
        {
            var allowed = NotesMaxLength - GroupNoteShort(Lang, dto.GuestCount, roomIds.Count).Length - 3;
            if (dto.Notes.Length > allowed)
                ModelState.AddModelError(nameof(dto.Notes), string.Format(_translator["validation.max_length"], allowed));
        }

        if (!PaymentMethods.GuestSelectable.Contains(dto.PaymentMethod))
            ModelState.AddModelError(nameof(dto.PaymentMethod), _translator["validation.payment_method_invalid"]);
        else if (dto.PaymentMethod != PaymentMethods.CreditCard && !PaymentMethods.OfflineOffered(settings).Contains(dto.PaymentMethod))
            ModelState.AddModelError(nameof(dto.PaymentMethod), _translator["validation.payment_method_invalid"]);

        if (string.IsNullOrWhiteSpace(dto.GuestName))
            ModelState.AddModelError(nameof(dto.GuestName), _translator["validation.name_required"]);

        if (dto.CheckInDate == default || dto.CheckInDate < DateTime.Today)
            ModelState.AddModelError(nameof(dto.CheckInDate), _translator["validation.checkin_required"]);

        if (dto.CheckOutDate == default || dto.CheckOutDate <= dto.CheckInDate)
            ModelState.AddModelError(nameof(dto.CheckOutDate), _translator["validation.checkout_required"]);

        if (dto.GuestCount < 1 || dto.GuestCount > MaxBookingGuests)
            ModelState.AddModelError(nameof(dto.GuestCount), _translator["validation.guest_count_range"]);

        // Çocuk sayısı otelin "en fazla çocuk" ayarıyla sınırlı (SaaS); yaşlar bant içinde ve sayıyla tutmalı.
        if (dto.ChildCount < 0 || dto.ChildCount > GetMaximumChildCount(settings))
            ModelState.AddModelError(nameof(dto.ChildCount), _translator["validation.child_count_range"]);
        var ageError = ChildPolicy.FromSettings(settings).ValidateAgesTr(dto.ChildAges, dto.ChildCount);
        if (ageError != null) ModelState.AddModelError(nameof(dto.ChildCount), _translator["reservation.err.child_ages_required"]);

        if (string.IsNullOrWhiteSpace(dto.GuestPhone))
        {
            ModelState.AddModelError(nameof(dto.GuestPhone), _translator["validation.phone_required"]);
        }
        else
        {
            // Kural ve mesaj sihirbazdaki validatePhone ile aynı; mesaj beklenen biçimi söyler.
            if (!IVA.HotelManagement.Core.Helpers.GuestPhoneRule.IsValid(dto.GuestPhone, Lang))
                ModelState.AddModelError(nameof(dto.GuestPhone), _translator["validation.phone_format"]);
        }

        if (!string.IsNullOrEmpty(dto.GuestEmail) && !System.Text.RegularExpressions.Regex.IsMatch(dto.GuestEmail, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"))
            ModelState.AddModelError(nameof(dto.GuestEmail), _translator["validation.email_invalid"]);

        ValidateIdentity(dto, settings, identityType);
    }

    private bool CanEncryptIdentity =>
        HttpContext?.RequestServices?.GetService<ISensitiveDataProtector>() is { IsConfigured: true };

    /// <summary>
    /// Kimlik numarası (Heritage GuestIdentity): T.C. kimlik no kontrol haneleriyle, pasaport harf/rakam 5–30. Zorunluluk panel
    /// ayarıdır (<see cref="GuestIdentity.RequiredKey"/>); numara şifrelenemiyorsa zorunlu sayılmaz. Geçerliyse normalleştirilmiş
    /// haliyle ve türüyle kaydedilir (şifreli). Tür gönderilmediyse numaradan çıkarılır.
    /// </summary>
    private void ValidateIdentity(ReservationCreateDto dto, IReadOnlyDictionary<string, string?> settings, string? identityType)
    {
        if (string.IsNullOrWhiteSpace(dto.PassportNumber))
        {
            dto.PassportNumber = null;
            dto.IdentityDocumentType = null;
            if (GuestIdentity.IsRequired(settings, CanEncryptIdentity))
                ModelState.AddModelError(nameof(dto.PassportNumber), _translator["validation.identity_required"]);
            return;
        }

        var type = GuestIdentity.ParseType(identityType)
            ?? GuestIdentity.Infer(dto.PassportNumber);
        var normalized = type == GuestIdentity.TurkishIdentity
            ? GuestIdentity.NormalizeTc(dto.PassportNumber)
            : GuestIdentity.NormalizePassport(dto.PassportNumber);
        if (normalized == null)
        {
            ModelState.AddModelError(nameof(dto.PassportNumber), _translator[type == GuestIdentity.TurkishIdentity
                ? "validation.tc_invalid" : "validation.passport_invalid"]);
            return;
        }
        dto.PassportNumber = normalized;
        dto.IdentityDocumentType = type == GuestIdentity.TurkishIdentity ? GuestDocumentType.TurkishIdentity : GuestDocumentType.Passport;
    }

    // ===== POPULATE DROPDOWNS =====
    private Task<bool> CardPaymentAvailableAsync() =>
        _onlinePayment?.IsAvailableAsync() ?? _moduleService.IsEnabledAsync(ModuleKeys.OnlinePayment);

    private async Task PopulateDropdowns(IReadOnlyDictionary<string, string?> settings)
    {
        var onlinePaymentEnabled = await CardPaymentAvailableAsync();

        // Değerler ödeme yönteminin kodu ("CreditCard"; PaymentMethods.GuestSelectable ile aynı küme); sihirbaz kart seçimini bu adla tanır.
        var paymentMethods = new List<SelectListItem>();
        if (onlinePaymentEnabled)
            paymentMethods.Add(new SelectListItem
            {
                Value = PaymentMethods.CreditCard,
                Text = _translator["payment.online_method_label"]
            });

        var offered = PaymentMethods.OfflineOffered(settings);
        if (offered.Contains(PaymentMethods.BankTransfer))
            paymentMethods.Add(new() { Value = PaymentMethods.BankTransfer, Text = _translator["payment.bank_title"] });
        if (offered.Contains(PaymentMethods.WesternUnion))
            paymentMethods.Add(new() { Value = PaymentMethods.WesternUnion, Text = _translator["payment.western_union_label"] });
        if (offered.Contains(PaymentMethods.PayAtHotel))
            paymentMethods.Add(new() { Value = PaymentMethods.PayAtHotel, Text = _translator["payment.pay_at_hotel_label"] });

        ViewBag.PaymentMethods = paymentMethods;
        ViewBag.ContactPhone = settings.GetValueOrDefault("contact_phone") ?? "";
        SetOfflinePaymentDetails(settings);
        // Havale anahtarı kapalıysa (IBAN durur) sihirbaz hesap bilgisini gizli blokta da basmaz. Onay sayfası, bekleyen
        // havale rezervasyonunun hesabını göstermeye devam eder.
        if (!offered.Contains(PaymentMethods.BankTransfer))
            ViewBag.BankName = ViewBag.BankIban = ViewBag.BankAccountHolder = "";

        // W-03: panelin eski sabit metni (14:00/12:00/48 saat) otelin notu sayılmaz; koşullar ayarlardan gösterilir.
        ViewBag.ReservationInfoLines = ReservationInfoNotes.Lines(settings, Lang).ToList();
    }

    // Sihirbaz ve onay sayfası aynı hesap bilgisini gösterir.
    private void SetOfflinePaymentDetails(IReadOnlyDictionary<string, string?> settings)
    {
        ViewBag.BankName = settings.GetValueOrDefault("payment_bank_name") ?? "";
        ViewBag.BankIban = settings.GetValueOrDefault("payment_bank_iban") ?? "";
        ViewBag.BankAccountHolder = settings.GetValueOrDefault("payment_bank_account_holder") ?? "";
        ViewBag.WuReceiverName = settings.GetValueOrDefault("payment_wu_receiver_name") ?? "";
        ViewBag.WuReceiverCountry = settings.GetValueOrDefault("payment_wu_receiver_country") ?? "";
        ViewBag.WuNote = settings.GetValueOrDefault($"payment_wu_note_{Lang}")
            ?? settings.GetValueOrDefault("payment_wu_note_tr") ?? "";
    }

    internal static int GetMaximumChildCount(IReadOnlyDictionary<string, string?> settings)
    {
        var maximumChildCount = int.TryParse(settings.GetValueOrDefault("maximum_child_count"), out var count) ? count : 4;
        return Math.Clamp(maximumChildCount, 0, 8);
    }

    private static ExtraServiceTranslationDto? PickExtraServiceTranslation(
    IEnumerable<ExtraServiceTranslationDto> translations,
    string? lang)
    {
        lang = string.IsNullOrWhiteSpace(lang) ? "tr" : lang.ToLowerInvariant();

        return translations.FirstOrDefault(x => x.LanguageCode.Equals(lang, StringComparison.OrdinalIgnoreCase))
            ?? translations.FirstOrDefault(x => x.LanguageCode.Equals("tr", StringComparison.OrdinalIgnoreCase))
            ?? translations.FirstOrDefault();
    }

    // ===== MİSAFİR TAKİP SAYFASI (Heritage, tasarım T2c) =====
    // /Reservation/Track        → sorgulama formu
    // /Reservation/Track?t=…    → rezervasyon durumu (SaaS: Heritage'daki GUID takip kodu yerine misafir erişim belirteci)
    [HttpGet]
    public async Task<IActionResult> Track(string? t = null)
    {
        var settings = await _settingService.GetAllAsync();
        ViewBag.ReservationCodePrefix = settings.TryGetValue(ReservationCode.SettingKey, out var codePrefix)
            ? codePrefix : ReservationCode.DefaultPrefix;
        if (HttpContext.Items.ContainsKey(GuestReservationAccess.InvalidLegacyTrackingLink))
        {
            TempData["TrackError"] = "not_found";
            return View(model: null);
        }
        if (_tracking == null || string.IsNullOrEmpty(t))
            return View(model: null);

        var dto = await _tracking.GetByAccessTokenAsync(t);
        if (dto == null)
        {
            TempData["TrackError"] = "not_found";
            return View(model: null);
        }
        GuestReservationAccess.ProtectResponse(Response);

        ViewBag.WhatsAppNumber = settings.GetValueOrDefault("whatsapp_number") ?? "";
        ViewBag.ContactPhone = settings.GetValueOrDefault("contact_phone") ?? "";
        return View(dto);
    }

    // Belirteci bilmeyen misafir: rezervasyon no + e-posta/telefon ile takip sayfasına ulaşır. Hız sınırı tahmine karşı;
    // eşleşmeyince hangi alanın yanlış olduğu söylenmez.
    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("reservationLookupByIp")]
    public async Task<IActionResult> TrackLookup(string? reservationId, string? emailOrPhone)
    {
        // Misafir numarayı e-postadaki biçimde (#RES-00012) yazabilir.
        var token = _tracking != null && ReservationCode.TryParse(reservationId, out var id)
            ? await _tracking.FindAccessTokenAsync(id, emailOrPhone ?? "")
            : null;

        if (token == null)
        {
            TempData["TrackError"] = "lookup_failed";
            return Redirect(WithLangPrefix("/Reservation/Track", Lang));
        }
        return Redirect(WithLangPrefix("/Reservation/Track" + GuestAccessTokens.Query(token), Lang));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("reservationCheckByIp")]
    public async Task<IActionResult> TrackCancelRequest(string? t, string? message)
    {
        if (_tracking == null) return NotFound();
        var (success, resultCode) = await _tracking.RequestCancellationAsync(t, message);
        if (resultCode == "not_found") return NotFound();

        TempData[success ? "TrackSuccess" : "TrackError"] = resultCode;
        return Redirect(WithLangPrefix("/Reservation/Track" + GuestAccessTokens.Query(t), Lang));
    }
}
