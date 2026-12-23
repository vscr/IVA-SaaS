using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Application.Services;

public class ReservationService : IReservationService
{
    private readonly IReservationRepository _reservationRepository;
    private readonly IRoomRepository _roomRepository;
    private readonly IRoomPricingService _pricingService;
    private readonly IBlockedDateService _blockedDateService;
    private readonly ITranslator _translator;
    private readonly ILookupService _lookups;
    private readonly IExtraServiceService _extraServiceService;
    private readonly TenantMemoryCache _cache;
    private readonly ApplicationDbContext _db;
    private readonly ICancellationPolicyService? _cancellationPolicyService;
    private readonly IRatePlanService? _ratePlans;   // Heritage fiyat planları
    private readonly ISensitiveDataProtector? _protector;   // Heritage: kimlik/pasaport no şifreli
    private readonly ITenantContext? _tenant;

    public ReservationService(
        IReservationRepository reservationRepository,
        IRoomRepository roomRepository,
        IRoomPricingService pricingService,
        IBlockedDateService blockedDateService,
        ITranslator translator,
        IExtraServiceService extraServiceService,
        TenantMemoryCache cache,
        ApplicationDbContext db,
        ICancellationPolicyService? cancellationPolicyService = null,
        IRatePlanService? ratePlans = null,
        ILookupService? lookups = null,
        ISensitiveDataProtector? protector = null,
        ITenantContext? tenant = null)
    {
        _tenant = tenant;
        _protector = protector;
        _ratePlans = ratePlans;
        _lookups = lookups ?? new LookupService(db, cache);
        _reservationRepository = reservationRepository;
        _roomRepository = roomRepository;
        _pricingService = pricingService;
        _blockedDateService = blockedDateService;
        _translator = translator;
        _extraServiceService = extraServiceService;
        _cache = cache;
        _db = db;
        _cancellationPolicyService = cancellationPolicyService;
    }

    public async Task<(bool Success, string? Error, int? ReservationId)> CreateReservationAsync(ReservationCreateDto dto)
    {
        var invalid = await ValidateNewReservationAsync(dto);
        if (invalid != null)
            return (false, invalid, null);

        // Availability re-check, pricing and insert run under the tenant+room allocation lock.
        var outcome = await RoomAllocationLock.RunAsync<(bool Success, string? Error, int? ReservationId)>(_db, new[] { dto.RoomId }, async () =>
        {
            var built = await BuildReservationAsync(dto);
            if (built.Reservation == null)
                return (false, built.Error, null);
            var created = await _reservationRepository.CreateAsync(built.Reservation);
            return (true, null, created.Id);
        });

        if (outcome.Success)
            InvalidateAvailabilityCache(dto.CheckInDate, dto.CheckOutDate, dto.RoomId);
        return outcome;
    }

    public async Task<(bool Success, string? Error, IReadOnlyList<int> ReservationIds)> CreateGroupReservationAsync(IReadOnlyList<ReservationCreateDto> rooms)
    {
        var (code, error, ids) = await CreateBookingAsync(rooms);
        return (code == BookingQuoteCode.Ok, error, ids);
    }

    public async Task<(BookingQuoteCode Code, string? Error, IReadOnlyList<int> ReservationIds)> CreateBookingAsync(IReadOnlyList<ReservationCreateDto> rooms)
    {
        if (rooms.Count == 0)
            return (BookingQuoteCode.Invalid, "Rezervasyon için en az bir oda seçilmelidir.", Array.Empty<int>());
        if (rooms.Select(r => r.RoomId).Distinct().Count() != rooms.Count)
            return (BookingQuoteCode.Invalid, "Aynı oda bir grup rezervasyonunda birden fazla kez seçilemez.", Array.Empty<int>());
        foreach (var dto in rooms)
        {
            var invalid = await ValidateNewReservationAsync(dto);
            if (invalid != null)
                return (BookingQuoteCode.Invalid, invalid, Array.Empty<int>());
        }

        // All rooms are locked in ascending order, every room is re-checked, and nothing is written unless all pass.
        var outcome = await RoomAllocationLock.RunAsync<(BookingQuoteCode Code, string? Error, IReadOnlyList<int> ReservationIds)>(
            _db, rooms.Select(r => r.RoomId), async () =>
        {
            var built = new List<Reservation>();
            var groupToken = GuestAccessTokens.Create(); // one guest link secret for the whole group
            foreach (var dto in rooms)
            {
                var room = await BuildReservationAsync(dto);
                if (room.Reservation == null)
                    return (room.Code, room.Error, Array.Empty<int>());
                room.Reservation.GuestAccessToken = groupToken;
                built.Add(room.Reservation);
            }
            _db.Reservations.AddRange(built);
            await _db.SaveChangesAsync();
            return (BookingQuoteCode.Ok, null, built.Select(r => r.Id).ToList());
        });

        if (outcome.Code == BookingQuoteCode.Ok)
            foreach (var dto in rooms)
                InvalidateAvailabilityCache(dto.CheckInDate, dto.CheckOutDate, dto.RoomId);
        return outcome;
    }

    // Heritage QuoteAsync: kayıtla AYNI kurulum (BuildReservationAsync) — müsaitlik, kalış kuralı, plan, çocuk ücreti, ek hizmet,
    // koşul. Kilit alınmaz ve hiçbir şey yazılmaz; kesin karar kayıtta kilit altında yeniden verilir.
    public async Task<BookingQuoteDto> QuoteAsync(IReadOnlyList<ReservationCreateDto> rooms)
    {
        if (rooms.Count == 0 || rooms.Select(r => r.RoomId).Distinct().Count() != rooms.Count)
            return BookingQuoteDto.Fail(BookingQuoteCode.Invalid, Msg("validation.invalid_occupancy", "Oda seçimi geçersiz."));

        var lines = new List<BookingQuoteRoomDto>();
        ActiveRatePlan? plan = null;
        ResolvedCancellationPolicyDto? firstPolicy = null;
        decimal prepayment = 0;
        foreach (var dto in rooms)
        {
            var invalid = await ValidateNewReservationAsync(dto);
            if (invalid != null)
                return BookingQuoteDto.Fail(BookingQuoteCode.Invalid, invalid);

            var built = await BuildReservationAsync(dto);
            if (built.Reservation == null)
                return BookingQuoteDto.Fail(built.Code, built.Error);

            var reservation = built.Reservation;
            plan ??= built.Plan;
            firstPolicy ??= built.Policy;
            var roomPolicyText = built.Policy != null && _cancellationPolicyService != null
                ? _cancellationPolicyService.BuildSummaryText(built.Policy, built.Plan)
                : null;
            prepayment += built.Policy?.PrepaymentAmount ?? 0;
            lines.Add(new BookingQuoteRoomDto
            {
                RoomId = dto.RoomId,
                RoomName = built.RoomName ?? string.Empty,
                GuestCount = dto.GuestCount,
                ChildCount = dto.ChildCount,
                ChildAges = dto.ChildAges?.ToList() ?? new List<int>(),
                Nights = (dto.CheckOutDate - dto.CheckInDate).Days,
                RoomPrice = built.RoomPrice,
                ChildFee = built.ChildFee,
                Total = reservation.TotalPrice,
                RatePlan = built.Plan,
                Board = built.Board,
                PolicyText = roomPolicyText,
                Policy = built.Policy,
                ExtraServices = reservation.ExtraServices.Select(e => new SelectedExtraServiceDto
                {
                    ExtraServiceId = e.ExtraServiceId,
                    ExtraServiceName = e.ExtraServiceName,
                    PricingType = e.PricingType,
                    Price = e.Price,
                    TotalAmount = e.TotalAmount
                }).ToList()
            });
        }

        // Heritage: plan seçiliyse misafire o planın koşulu gösterilir (kayıtta dondurulanla aynı hesap). Grupta koşul
        // grubun toplam kişisiyle tek; ön ödeme tutarı odaların toplamı. Standart'ta arama/oda yanıtındaki koşul kalır.
        // Odalar farklı planda ise ortak koşul yoktur: her odanın koşulu kendi satırındadır.
        if (lines.Select(l => l.RatePlan?.Id).Distinct().Count() > 1)
            plan = null;
        string? policyText = null;
        if (plan != null && firstPolicy != null && _cancellationPolicyService != null)
        {
            if (prepayment > 0) firstPolicy.PrepaymentAmount = prepayment;
            policyText = _cancellationPolicyService.BuildSummaryText(firstPolicy, plan);
        }

        return new BookingQuoteDto
        {
            Code = BookingQuoteCode.Ok,
            Total = lines.Sum(l => l.Total),
            RatePlan = plan,
            PolicyText = policyText,
            Rooms = lines
        };
    }

    // Checks that do not depend on other bookings; safe to run before the allocation lock.
    private async Task<string?> ValidateNewReservationAsync(ReservationCreateDto dto)
    {
        // 1. Oda var mı ve aktif mi?
        var room = await _roomRepository.GetByIdAsync(dto.RoomId);
        if (room == null)
            return "Seçilen oda bulunamadı.";

        if (!room.IsActive)
            return "Seçilen oda şu anda aktif değildir.";

        // 2. Tarih validasyonu
        if (!dto.IsAdminOverride && dto.CheckInDate < DateTime.Today)
            return "Giriş tarihi bugünden önce olamaz.";

        if (dto.CheckOutDate <= dto.CheckInDate)
            return "Çıkış tarihi giriş tarihinden sonra olmalıdır.";

        if (dto.GuestCount < 1 || dto.ChildCount < 0)
            return "Yetişkin ve çocuk sayısı geçerli olmalıdır.";

        // 3. Kapasite kontrolü
        if (dto.GuestCount > room.Capacity)
            return $"Bu oda maksimum {room.Capacity} kişiliktir.";
        if (dto.ChildCount > room.MaxChildren)
            return room.MaxChildren == 0 ? "Bu odaya çocuk eklenemez."
                : $"Bu odaya en fazla {room.MaxChildren} çocuk eklenebilir.";
        var policy = await ChildPolicyLoader.LoadAsync(_db);
        var ageError = policy.ValidateAgesTr(dto.ChildAges, dto.ChildCount,
            allowMissing: dto.IsAdminOverride && dto.TotalPriceOverride.HasValue);
        if (ageError != null) return ageError;

        return null;
    }

    /// <summary>Kurulan (henüz yazılmamış) rezervasyon ve teklif dökümü; kurulamadıysa hata türü ve mesajı.</summary>
    private sealed record BuiltReservation(Reservation? Reservation, BookingQuoteCode Code, string? Error,
        string? RoomName = null, decimal RoomPrice = 0, decimal ChildFee = 0,
        ActiveRatePlan? Plan = null, ResolvedCancellationPolicyDto? Policy = null, BoardType Board = BoardType.RoomOnly)
    {
        public static BuiltReservation Fail(BookingQuoteCode code, string error) => new(null, code, error);
    }

    // Must run under RoomAllocationLock for a write: availability, blocked days, server-side price and extras.
    // QuoteAsync calls it without the lock and discards the result.
    private async Task<BuiltReservation> BuildReservationAsync(ReservationCreateDto dto)
    {
        // 4. Çakışma kontrolü
        var hasConflict = await _reservationRepository.HasConflictAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate);
        if (hasConflict)
            return BuiltReservation.Fail(BookingQuoteCode.Unavailable, "Seçilen tarihler için bu oda müsait değildir.");

        // 5. Bloke gün kontrolü — Admin panelinden (IsAdminOverride=true) geliyorsa
        // bloke günü bilerek eziyor olabilir (ör. Booking/Airbnb'den blok olarak
        // görünen ama gerçekte misafir rezervasyonu olan bir tarih aralığına elle
        // kayıt girmek gibi). Bu davranış UpdateReservationAsync ile tutarlı hale
        // getirildi — daha önce sadece Update'te vardı, Create'te eksikti.
        var isBlocked = await _blockedDateService.IsRoomBlockedAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate);
        if (isBlocked && !dto.IsAdminOverride)
            return BuiltReservation.Fail(BookingQuoteCode.Unavailable, "Seçilen tarihler için bu oda müsait değildir.");

        // 5b. Kalış kuralları (Heritage): satış durdurma, giriş/çıkış kapalı gün, en az ve en çok gece. Misafir geçemez; panel (IsAdminOverride)
        // kendi ekranında uyarı gösterip onayla geçer, bu yüzden burada denetlenmez.
        if (!dto.IsAdminOverride && await StayRuleErrorAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate) is { } stayError)
            return BuiltReservation.Fail(BookingQuoteCode.Unavailable, stayError);

        // 6. Panel dahil seçilen planı tenant kapsamında yeniden doğrula. Admin fiyat/kalış override'ı
        // pasif, silinmiş veya başka otele ait bir planın kullanılmasına izin vermez.
        ActiveRatePlan? plan = null;
        if (dto.RatePlanId.HasValue)
        {
            plan = dto.RatePlanId <= 0 || _ratePlans == null ? null : await _ratePlans.FindActiveAsync(dto.RatePlanId.Value);
            if (plan == null)
                return BuiltReservation.Fail(BookingQuoteCode.RatePlanUnavailable, Msg("reservation.err.rate_plan_unavailable",
                    "Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin."));
        }

        var room = await _roomRepository.GetByIdAsync(dto.RoomId);
        if (room == null) return BuiltReservation.Fail(BookingQuoteCode.Unavailable, "Seçilen oda bulunamadı.");

        // 6b. Pansiyon tipi (docs/RATE_PLAN_BOARD_TYPES.md): planın tipi, boşsa odanın Standart tipi. Standart'la aynı
        // öğünü pahalıya satan plan o odada misafire sunulmaz; panel bilerek seçebilir.
        if (plan != null && !dto.IsAdminOverride
            && BoardTypes.HiddenForRoom(plan.Board, plan.AdjustmentPercent, plan.NonRefundable, room.PriceIncludesBreakfast))
            return BuiltReservation.Fail(BookingQuoteCode.RatePlanUnavailable, Msg("reservation.err.rate_plan_unavailable",
                "Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin."));
        var board = BoardTypes.Effective(plan?.Board, room.PriceIncludesBreakfast);

        // 7. Fiyat hesapla. Plan yüzdesi oda bedeline ve çocuk ücretine AYRI uygulanır (formdaki hesapla aynı);
        // ek hizmetler plandan etkilenmez.
        decimal totalPrice;
        decimal roomPrice = 0, childPrice = 0;
        if (dto.TotalPriceOverride.HasValue && dto.IsAdminOverride)
        {
            totalPrice = dto.TotalPriceOverride.Value;
        }
        else
        {
            var roomTotal = await _pricingService.CalculateTotalPriceAsync(
                dto.RoomId, dto.CheckInDate, dto.CheckOutDate, dto.GuestCount);
            decimal childFee = 0;
            if (dto.ChildCount > 0)
            {
                var policy = await ChildPolicyLoader.LoadAsync(_db);
                childFee = policy.Fee(dto.ChildAges, room.ExtraGuestPrice,
                    (dto.CheckOutDate - dto.CheckInDate).Days);
            }
            roomPrice = plan == null ? roomTotal : RatePlanPricing.Apply(roomTotal, plan.AdjustmentPercent);
            childPrice = plan == null ? childFee : RatePlanPricing.Apply(childFee, plan.AdjustmentPercent);
            totalPrice = roomPrice + childPrice; // = RatePlanPricing.Stay
        }

        // 8. Ek hizmet fiyatlarını DB'den doğrula ve ekle
        var resolvedExtraServices = new List<SelectedExtraServiceDto>();

        if (!dto.IsAdminOverride && dto.SelectedExtraServices != null && dto.SelectedExtraServices.Any())
        {
            int nights = (dto.CheckOutDate - dto.CheckInDate).Days;
            var roomExtraServices = await _extraServiceService.GetActiveByRoomIdAsync(dto.RoomId);

            foreach (var selected in dto.SelectedExtraServices)
            {
                // DB'den gerçek fiyatı al — JS'ten gelen fiyata güvenme
                // Heritage: seçilen hizmet bu odada artık sunulmuyorsa (pasifleşti/odadan kaldırıldı) misafir gördüğü
                // dökümle kayıt yapamaz; sessizce düşürülmez, sihirbaz güncel listeyi alır.
                var dbService = roomExtraServices.FirstOrDefault(x => x.ExtraServiceId == selected.ExtraServiceId);
                if (dbService == null)
                {
                    var serviceName = await _db.ExtraServices.AsNoTracking()
                        .Where(x => x.Id == selected.ExtraServiceId).Select(x => x.Name).FirstOrDefaultAsync() ?? "";
                    return BuiltReservation.Fail(BookingQuoteCode.ExtraServiceUnavailable, string.Format(
                        Msg("reservation.err.extra_unavailable", "\"{0}\" hizmeti {1} için artık sunulmuyor. Lütfen seçiminizi kontrol edin."),
                        serviceName, room.Name));
                }

                decimal realPrice = dbService.Price;
                decimal totalAmount = ExtraServicePrice.StayAmount(dbService.PricingType, realPrice, dto.GuestCount, nights);

                totalPrice += totalAmount;

                resolvedExtraServices.Add(new SelectedExtraServiceDto
                {
                    ExtraServiceId = selected.ExtraServiceId,
                    Price = realPrice,
                    PricingType = dbService.PricingType,
                    TotalAmount = totalAmount,
                    ExtraServiceName = dbService.ExtraServiceName
                });
            }
        }

        // 9. Misafir sitesi veya açıkça plan seçilen panel kaydında koşulu dondur.
        // Plansız panel/acente/kanal kayıtlarının mevcut davranışı korunur.
        // Koşulu seçen kişi sayısı grupta grubun toplamıdır (PolicyGuestCount); ön ödeme tutarı bu odanın kişisiyle.
        ResolvedCancellationPolicyDto? cancellation = null;
        string? policyText = null;
        if ((!dto.IsAdminOverride || plan != null) && _cancellationPolicyService != null)
        {
            cancellation = await _cancellationPolicyService.ResolveAsync(
                dto.CheckInDate, dto.PolicyGuestCount ?? dto.GuestCount, dto.CheckOutDate, dto.RoomId,
                pricingGuestCount: dto.GuestCount, childAges: dto.ChildAges);
            ApplyRatePlan(cancellation, plan, totalPrice, (dto.CheckOutDate - dto.CheckInDate).Days);
            policyText = _cancellationPolicyService.BuildSummaryText(cancellation, plan);
            if (policyText.Length > 1500) policyText = policyText[..1500];
        }
        var nonRefundable = plan?.NonRefundable == true;

        // Vergi dökümü (Heritage TaxPolicy): açıksa oranlar misafir sitesi kaydına dondurulur; panel/acente/kanal kaydında yok.
        var (taxVat, taxAccommodation) = dto.IsAdminOverride
            ? ((decimal?)null, (decimal?)null)
            : (await TaxPolicyLoader.LoadAsync(_db)).Snapshot();

        // 10. Rezervasyon oluştur
        var reservation = new Reservation
        {
            // İade edilmez planda koşul adı plan adıdır ve ücretsiz iptal tarihi yoktur.
            CancellationPolicyName = nonRefundable ? plan!.Name : cancellation?.PolicyName,
            FreeCancellationUntil = nonRefundable ? null : cancellation?.FreeCancellationUntil,
            RatePlanName = plan?.Name,
            NonRefundable = nonRefundable,
            BoardType = board,
            TaxVatRate = taxVat,
            TaxAccommodationRate = taxAccommodation,
            PrepaymentNights = cancellation?.EffectivePrepaymentNights ?? 0,
            PrepaymentAmount = cancellation?.PrepaymentAmount ?? 0m,
            CancellationPolicyText = policyText,
            RoomId = dto.RoomId,
            CheckInDate = dto.CheckInDate,
            CheckOutDate = dto.CheckOutDate,
            GuestName = dto.GuestName,
            GuestPhone = dto.GuestPhone,
            GuestEmail = dto.GuestEmail,
            // Heritage: şifreli; koruyucu yoksa kaydedilmez (düz metin yazılmaz).
            PassportNumber = PassportProtection.Protect(_protector, dto.PassportNumber),
            IdentityDocumentType = IdentityTypeFor(dto.PassportNumber, dto.IdentityDocumentType),
            GuestCount = dto.GuestCount,
            ChildCount = dto.ChildCount,
            ChildAges = ChildPolicy.FormatAges(dto.ChildAges),
            Source = dto.Source,
            PaymentMethod = dto.PaymentMethod,
            Currency = "TL",
            TotalPrice = totalPrice,
            PaidAmount = 0,
            Status = ReservationStatus.Pending,
            Notes = dto.Notes,
            ExternalId = dto.ExternalId,
            TermsAcceptedAt = dto.IsAdminOverride ? null : dto.TermsAcceptedAt,
            TermsVersion = dto.IsAdminOverride ? null : dto.TermsVersion,
            TermsLanguage = dto.IsAdminOverride ? null : dto.TermsLanguage
        };

        // 11. Ek hizmetler rezervasyonla aynı kayıtta (tek SaveChanges) yazılır.
        foreach (var es in resolvedExtraServices)
        {
            reservation.ExtraServices.Add(new ReservationExtraService
            {
                ExtraServiceId = es.ExtraServiceId,
                Price = es.Price,
                PricingType = es.PricingType,
                TotalAmount = es.TotalAmount,
                ExtraServiceName = es.ExtraServiceName
            });
        }
        return new BuiltReservation(reservation, BookingQuoteCode.Ok, null, room.Name, roomPrice, childPrice, plan, cancellation, board);
    }

    /// <summary>
    /// Heritage: plan seçiliyse dondurulacak koşul. İade edilmezde ön ödeme odanın toplamı (ek hizmetler dahil) ve gece
    /// sayısının tamamı; diğer planlarda ilk N gecenin tutarına plan yüzdesi uygulanır (toplamı aşmaz).
    /// Form özeti (ReservationController) aynı hesabı kullanır.
    /// </summary>
    public static void ApplyRatePlan(ResolvedCancellationPolicyDto policy, ActiveRatePlan? plan, decimal total, int nights)
    {
        if (plan?.NonRefundable == true)
        {
            policy.PrepaymentAmount = total;
            policy.EffectivePrepaymentNights = nights;
        }
        else if (plan != null && policy.PrepaymentAmount is decimal amount)
        {
            policy.PrepaymentAmount = Math.Min(RatePlanPricing.Apply(amount, plan.AdjustmentPercent), total);
        }
    }

    /// <summary>Misafir dilinde kalış kuralı hatası; kurala uyuyorsa null. Önce satış durdurma, giriş, çıkış, en az gece, en çok gece.</summary>
    private async Task<string?> StayRuleErrorAsync(int roomId, DateTime checkIn, DateTime checkOut)
    {
        var check = await new StayRuleService(_db).CheckAsync(roomId, checkIn, checkOut);
        if (check.Ok) return null;
        var roomName = await _db.Rooms.AsNoTracking().Where(r => r.Id == roomId).Select(r => r.Name).FirstOrDefaultAsync() ?? "";
        return StayRules.GuestError(check, roomName, Msg);
    }

    /// <summary>Çeviri varsa o; yoksa (çeviri eklenmemiş/istek bağlamı yok) Türkçe metin.</summary>
    private string Msg(string key, string turkish)
    {
        var value = _translator[key];
        return string.IsNullOrWhiteSpace(value) || value == key || value == $"[{key}]" ? turkish : value;
    }

    public async Task<ReservationConfirmDto?> GetConfirmationAsync(int id)
    {
        var reservation = await _db.Reservations.AsNoTracking().Include(r => r.Room).Include(r => r.ExtraServices)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (reservation == null) return null;
        var (sources, payments) = await NamesAsync();
        var dto = ToConfirmation(reservation, sources, payments);
        // Kartla ödeme durumu (Heritage): onay sayfası ve panel aynı hesabı kullanır; grupta tüm odaların ödemeleri.
        dto.CardPaymentState = (await CardPaymentStateLoader.LoadAsync(_db, [reservation])).GetValueOrDefault(reservation.Id);
        return dto;
    }

    public async Task<IReadOnlyList<ReservationConfirmDto>> GetGroupConfirmationsAsync(string groupKey)
    {
        if (string.IsNullOrWhiteSpace(groupKey) || !groupKey.StartsWith(GroupKeyPrefix, StringComparison.Ordinal))
            return Array.Empty<ReservationConfirmDto>();
        var members = await _db.Reservations.AsNoTracking().Include(r => r.Room).Include(r => r.ExtraServices)
            .Where(r => r.ExternalId == groupKey).OrderBy(r => r.Id).ToListAsync();
        var (sources, payments) = await NamesAsync();
        return members.Select(r => ToConfirmation(r, sources, payments)).ToList();
    }

    public async Task<ReservationGroupInfo> GetGroupInfoAsync(int reservationId)
    {
        var self = await _db.Reservations.AsNoTracking()
            .Where(r => r.Id == reservationId)
            .Select(r => new { r.Id, r.ExternalId, r.Status, r.PaidAmount })
            .SingleOrDefaultAsync();
        if (self == null) return new(null, [], 0);
        if (self.ExternalId?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) != true)
        {
            var cardPaid = await _db.PaymentEntries.AsNoTracking()
                .Where(e => e.ReservationId == self.Id && e.PaymentId != null)
                .SumAsync(e => (decimal?)e.Amount) ?? 0m;
            return new(null, ReservationStatusRules.IsClosed(self.Status) ? [] : [self.Id],
                self.PaidAmount, Math.Max(0, cardPaid), Math.Max(0, cardPaid));
        }
        var members = await _db.Reservations.AsNoTracking()
            .Where(r => r.ExternalId == self.ExternalId)
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Status, r.PaidAmount })
            .ToListAsync();
        var ids = members.Select(r => r.Id).ToList();
        var cardEntries = await _db.PaymentEntries.AsNoTracking()
            .Where(e => ids.Contains(e.ReservationId) && e.PaymentId != null)
            .Select(e => new { e.ReservationId, e.Amount }).ToListAsync();
        return new(self.ExternalId,
            members.Where(r => !ReservationStatusRules.IsClosed(r.Status)).Select(r => r.Id).ToList(),
            members.Sum(r => r.PaidAmount),
            Math.Max(0, cardEntries.Where(e => e.ReservationId == self.Id).Sum(e => e.Amount)),
            Math.Max(0, cardEntries.Sum(e => e.Amount)));
    }

    public async Task<string?> GetGuestAccessTokenAsync(int reservationId) =>
        await _db.Reservations.AsNoTracking().Where(r => r.Id == reservationId).Select(r => r.GuestAccessToken).SingleOrDefaultAsync();

    private const string GroupKeyPrefix = ReservationGroupKey.Prefix;

    private ReservationConfirmDto ToConfirmation(Reservation reservation, LookupNames sources, LookupNames payments)
    {
        return new ReservationConfirmDto
        {
            ReservationId = reservation.Id,
            RoomName = reservation.Room.Name,
            RoomCode = reservation.Room.RoomCode,
            CheckInDate = reservation.CheckInDate,
            CheckOutDate = reservation.CheckOutDate,
            NightCount = (reservation.CheckOutDate - reservation.CheckInDate).Days,
            GuestName = reservation.GuestName,
            GuestPhone = reservation.GuestPhone,
            GuestEmail = reservation.GuestEmail,
            PassportNumber = PassportProtection.Reveal(_protector, reservation.PassportNumber),
            IdentityDocumentType = reservation.IdentityDocumentType,
            GuestCount = reservation.GuestCount,
            ChildCount = reservation.ChildCount,
            ChildAges = ChildPolicy.ParseAges(reservation.ChildAges)?.ToList(),
            TotalPrice = reservation.TotalPrice,
            Currency = reservation.Currency,
            PaymentMethod = GuestFacingName(payments, "payment", reservation.PaymentMethod),
            Source = GuestFacingName(sources, "source", reservation.Source),
            Status = GetStatusText(reservation.Status),
            Notes = reservation.Notes,
            PaidAmount = reservation.PaidAmount,
            CreatedAt = reservation.CreatedAt,
            StatusRaw = reservation.Status.ToString(),
            InvoiceIssued = reservation.InvoiceIssued,
            PaymentMethodRaw = reservation.PaymentMethod.ToString(),
            AccessToken = reservation.GuestAccessToken,
            GroupKey = reservation.ExternalId?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) == true ? reservation.ExternalId : null,
            CancellationPolicyName = reservation.CancellationPolicyName,
            FreeCancellationUntil = reservation.FreeCancellationUntil,
            PrepaymentNights = reservation.PrepaymentNights,
            PrepaymentAmount = reservation.PrepaymentAmount,
            CancellationPolicyText = reservation.CancellationPolicyText,
            RatePlanName = reservation.RatePlanName,
            NonRefundable = reservation.NonRefundable,
            BoardType = reservation.BoardType,
            BreakfastIncluded = reservation.BreakfastIncluded,
            PriceOrigin = ReservationPlanText.OriginOf(reservation.Source, reservation.AgencyId, reservation.ExternalId, reservation.ImportOwner),
            TaxVatRate = reservation.TaxVatRate,
            TaxAccommodationRate = reservation.TaxAccommodationRate,
            ExtrasTotal = reservation.ExtraServices.Sum(e => e.TotalAmount),
            ExtraServices = reservation.ExtraServices.OrderBy(e => e.Id).Select(e => new ReservationExtraServiceLineDto
            {
                Name = e.ExtraServiceName, PricingType = e.PricingType, UnitPrice = e.Price, TotalAmount = e.TotalAmount
            }).ToList(),
            TermsAcceptedAt = reservation.TermsAcceptedAt,
            TermsVersion = reservation.TermsVersion,
            TermsLanguage = reservation.TermsLanguage,
            CancellationRequestedAt = reservation.CancellationRequestedAt,
            CancellationRequestMessage = reservation.CancellationRequestMessage,
        };
    }

    public async Task<bool> IsRoomAvailableAsync(int roomId, DateTime checkIn, DateTime checkOut)
    {
        var hasConflict = await _reservationRepository.HasConflictAsync(roomId, checkIn, checkOut);
        if (hasConflict) return false;

        var isBlocked = await _blockedDateService.IsRoomBlockedAsync(roomId, checkIn, checkOut);
        if (isBlocked) return false;

        return true;
    }

    public async Task<DateTime> GetFirstAvailableCheckInAsync(int roomId, DateTime fromDate, int maxDaysToSearch = 365)
    {
        var searchStart = fromDate.Date < DateTime.Today ? DateTime.Today : fromDate.Date;

        for (int i = 0; i < maxDaysToSearch; i++)
        {
            var candidateCheckIn = searchStart.AddDays(i);
            var candidateCheckOut = candidateCheckIn.AddDays(1);

            var available = await IsRoomAvailableAsync(roomId, candidateCheckIn, candidateCheckOut);
            if (available)
                return candidateCheckIn;
        }

        return searchStart;
    }

    /// <summary>
    /// Heritage (28.09.2026): tanımlar yalnız Türkçe (panel dili). Misafire giden sayfada Türkçe dışı dilde, kodun çeviri anahtarı
    /// varsa (enum.payment.banktransfer …) o kullanılır; yoksa panelde verilen Türkçe ad.
    /// </summary>
    private string GuestFacingName(LookupNames names, string group, string? code)
    {
        if (_translator.Lang != "tr" && !string.IsNullOrEmpty(code))
        {
            var translated = _translator[$"enum.{group}.{code.ToLowerInvariant()}"];
            if (!string.IsNullOrWhiteSpace(translated) && !translated.StartsWith('['))
                return translated;
        }
        return names[code];
    }

    private async Task<(LookupNames Sources, LookupNames Payments)> NamesAsync() =>
        (await _lookups.GetNamesAsync(LookupKind.ReservationSource), await _lookups.GetNamesAsync(LookupKind.PaymentMethod));

    private string GetStatusText(ReservationStatus status) => status switch
    {
        ReservationStatus.Pending => _translator["enum.status.pending"],
        ReservationStatus.Confirmed => _translator["enum.status.confirmed"],
        ReservationStatus.CheckedIn => _translator["enum.status.checkedin"],
        ReservationStatus.CheckedOut => _translator["enum.status.checkedout"],
        ReservationStatus.Cancelled => _translator["enum.status.cancelled"],
        ReservationStatus.NoShow => _translator["enum.status.noshow"],
        _ => _translator["enum.status.unknown"]
    };

    public async Task<PagedResult<ReservationListDto>> GetFilteredReservationsAsync(ReservationFilterDto filter)
    {
        var (items, totalCount) = await _reservationRepository.GetFilteredAsync(filter);
        var cardStates = await CardPaymentStateLoader.LoadAsync(_db, items);

        // Açılır detay: sayfadaki kayıtların ek hizmetleri (rezervasyon anındaki ad/fiyat).
        var ids = items.Select(r => r.Id).ToList();
        var extras = ids.Count == 0
            ? new Dictionary<int, List<ReservationExtraServiceLineDto>>()
            : (await _db.ReservationExtraServices.AsNoTracking()
                    .Where(e => ids.Contains(e.ReservationId))
                    .OrderBy(e => e.Id)
                    .ToListAsync())
                .GroupBy(e => e.ReservationId)
                .ToDictionary(g => g.Key, g => g.Select(e => new ReservationExtraServiceLineDto
                {
                    Name = e.ExtraServiceName,
                    PricingType = e.PricingType,
                    UnitPrice = e.Price,
                    TotalAmount = e.TotalAmount
                }).ToList());

        // Grup rezervasyonu: gruptaki toplam oda kaydı (sayfa dışındakiler ve iptaller dahil).
        var groupKeys = items.Select(r => r.ExternalId)
            .Where(k => k != null && k.StartsWith(GroupKeyPrefix, StringComparison.Ordinal))
            .Distinct().ToList();
        var groupSizes = groupKeys.Count == 0
            ? new Dictionary<string, int>()
            : await _db.Reservations.AsNoTracking()
                .Where(r => groupKeys.Contains(r.ExternalId))
                .GroupBy(r => r.ExternalId!)
                .Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count, StringComparer.Ordinal);

        string? GroupOf(Reservation r) =>
            r.ExternalId?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) == true ? r.ExternalId : null;

        // Eski misafir / kara liste rozetleri (Heritage Faz 6.8b).
        var badges = await GuestBadges.LoadAsync(_db, ids);
        var (sources, payments) = await NamesAsync();

        return new PagedResult<ReservationListDto>
        {
            Items = items.Select(r => new ReservationListDto
            {
                Id = r.Id,
                GuestName = r.GuestName,
                GuestPhone = r.GuestPhone,
                GuestEmail = r.GuestEmail,
                GuestCount = r.GuestCount,
                ChildCount = r.ChildCount,
                RoomName = r.Room.Name,
                RoomCode = r.Room.RoomCode,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                NightCount = (r.CheckOutDate - r.CheckInDate).Days,
                TotalPrice = r.TotalPrice,
                PaidAmount = r.PaidAmount,
                RemainingBalance = r.TotalPrice - r.PaidAmount,
                Status = GetStatusText(r.Status),
                StatusRaw = r.Status.ToString(),
                Source = sources[r.Source],
                PaymentMethod = payments[r.PaymentMethod],
                Currency = r.Currency,
                Notes = r.Notes,
                CreatedAt = r.CreatedAt,
                CardPaymentState = cardStates.GetValueOrDefault(r.Id),
                SourceRaw = r.Source.ToString(),
                PaymentMethodRaw = r.PaymentMethod.ToString(),
                ChildAges = r.ChildAges,
                ExtraServices = extras.GetValueOrDefault(r.Id) ?? [],
                RatePlanName = r.RatePlanName,
                NonRefundable = r.NonRefundable,
                BoardType = r.BoardType,
                BreakfastIncluded = r.BreakfastIncluded,
                PriceOrigin = ReservationPlanText.OriginOf(r.Source, r.AgencyId, r.ExternalId, r.ImportOwner),
                GroupId = GroupOf(r),
                GroupSize = GroupOf(r) is { } group ? groupSizes.GetValueOrDefault(group) : 0,
                IsReturningGuest = badges.GetValueOrDefault(r.Id).IsReturning,
                PreviousStayCount = badges.GetValueOrDefault(r.Id).PriorStays,
                IsBlacklistedGuest = badges.GetValueOrDefault(r.Id).IsBlacklisted
            }).ToList(),
            TotalCount = totalCount,
            Page = filter.Page,
            PageSize = filter.PageSize
        };
    }

    public Task<(decimal TotalPrice, decimal RemainingPayment)> GetFilteredPaymentTotalsAsync(ReservationFilterDto filter)
        => _reservationRepository.GetFilteredPaymentTotalsAsync(filter);

    public async Task<ReservationEditDto?> GetForEditAsync(int id)
    {
        var reservation = await _reservationRepository.GetByIdWithRoomAsync(id);
        if (reservation == null) return null;

        return new ReservationEditDto
        {
            Id = reservation.Id,
            RoomId = reservation.RoomId,
            CheckInDate = reservation.CheckInDate,
            CheckOutDate = reservation.CheckOutDate,
            GuestName = reservation.GuestName,
            GuestPhone = reservation.GuestPhone,
            GuestEmail = reservation.GuestEmail,
            PassportNumber = PassportProtection.Reveal(_protector, reservation.PassportNumber),
            IdentityDocumentType = reservation.IdentityDocumentType,
            GuestCount = reservation.GuestCount,
            ChildCount = reservation.ChildCount,
            ChildAges = ChildPolicy.ParseAges(reservation.ChildAges)?.ToList(),
            Source = reservation.Source,
            PaymentMethod = reservation.PaymentMethod,
            Status = reservation.Status,
            Currency = reservation.Currency,
            TotalPrice = reservation.TotalPrice,
            PaidAmount = reservation.PaidAmount,
            Notes = reservation.Notes,
            RoomName = reservation.Room.Name,
            Version = VersionOf(reservation)
        };
    }

    public async Task<(bool Success, string? Error)> UpdateReservationAsync(ReservationEditDto dto)
    {
        var currentRoomId = await CurrentRoomIdAsync(dto.Id);
        if (currentRoomId == null)
            return (false, "Rezervasyon bulunamadı.");

        var room = await _roomRepository.GetByIdAsync(dto.RoomId);
        if (room == null)
            return (false, "Oda bulunamadı.");

        if (dto.CheckOutDate <= dto.CheckInDate)
            return (false, "Çıkış tarihi giriş tarihinden sonra olmalıdır.");

        if (dto.GuestCount < 1 || dto.ChildCount < 0)
            return (false, "Yetişkin ve çocuk sayısı geçerli olmalıdır.");

        if (dto.GuestCount > room.Capacity)
            return (false, $"Bu oda maksimum {room.Capacity} kişiliktir.");

        // Current and target room are locked (ascending) and the row is re-read under the lock, so the re-check and the
        // move/date change are atomic and decided on the committed state. An edit prepared before a concurrent change
        // (e.g. the reservation was moved meanwhile) is refused instead of writing its stale room/dates back.
        var outcome = await RoomAllocationLock.RunAsync<(bool Success, string? Error)>(_db, new[] { currentRoomId.Value, dto.RoomId }, async () =>
        {
            var reservation = await LoadCurrentAsync(dto.Id);
            if (reservation == null)
                return (false, "Rezervasyon bulunamadı.");
            if (reservation.RoomId != currentRoomId.Value || dto.Version is { } version && !SameVersion(version, reservation))
                return (false, ChangedMeanwhile);
            var changedChildren = dto.ChildCount != reservation.ChildCount || dto.RoomId != reservation.RoomId;
            if (changedChildren && dto.ChildCount > room.MaxChildren)
                return (false, room.MaxChildren == 0 ? "Bu odaya çocuk eklenemez."
                    : $"Bu odaya en fazla {room.MaxChildren} çocuk eklenebilir.");
            var policy = await ChildPolicyLoader.LoadAsync(_db);
            var ageError = policy.ValidateAgesTr(dto.ChildAges, dto.ChildCount,
                allowMissing: reservation.ChildAges == null && dto.ChildCount == reservation.ChildCount);
            if (ageError != null) return (false, ageError);

            if (reservation.ImportOwner == ICalSyncService.AirbnbImportOwner && reservation.RoomId != dto.RoomId)
                return (false, "Airbnb iCal tarafından yönetilen rezervasyon başka odaya taşınamaz. Oda/feed eşleştirmesi için yetkili bakım ekibine başvurun.");

            if (reservation.Status == ReservationStatus.CheckedOut && dto.Status != ReservationStatus.CheckedOut)
                return (false, "Çıkış yapıldı statüsündeki rezervasyonların durumu değiştirilemez.");
            var statusError = reservation.Status == dto.Status ? null
                : StatusTransitionError(reservation.Status, dto.Status,
                    // Aynı kayıtta tarih öne alınıp giriş yapılabilir: giriş kuralı formdaki yeni tarihe bakar.
                    dto.Status == ReservationStatus.CheckedIn ? dto.CheckInDate : reservation.CheckInDate);
            if (statusError != null) return (false, statusError);

            // Düzenleme formuyla Gelmedi geri alınırken de yeni oda/tarihin boşluğu sınanır.

            var hasConflict = await _reservationRepository.HasConflictAsync(
                dto.RoomId, dto.CheckInDate, dto.CheckOutDate, dto.Id);
            if (hasConflict)
                return (false, "Seçilen tarihler için bu oda müsait değildir.");

            var isBlocked = await _blockedDateService.IsRoomBlockedAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate);
            if (isBlocked && !dto.IsAdminOverride)
                return (false, "Seçilen tarihler için bu oda müsait değildir.");

            // Heritage: toplam, alınmış ödemenin altına düşürülemez (önce tahsilatı geri al ya da iade et).
            if (dto.TotalPrice != reservation.TotalPrice && dto.TotalPrice < reservation.PaidAmount)
                return (false, $"Toplam tutar alınan ödemenin (₺{MoneyFormat.N2(reservation.PaidAmount)}) altına düşürülemez. " +
                    "Önce rezervasyon detayındaki Tahsilatlar'dan geri alın ya da iade yapın.");

            ApplyEdit(reservation, dto, changedChildren);
            ApplyIdentity(reservation, dto.PassportNumber);
            return await SaveTrackedAsync(reservation);
        });
        if (!outcome.Success)
            return outcome;

        InvalidateAvailabilityCache(dto.CheckInDate, dto.CheckOutDate, dto.RoomId);
        return (true, null);
    }

    /// <summary>
    /// Heritage: düzenlemede numara yalnız değiştiyse yeniden şifrelenir (aynı numara yeni şifreli değerle yazılıp kaydı değişmiş
    /// göstermesin); boşsa silinir. Koruyucu yoksa ve numara değiştiyse kaydedilmez.
    /// </summary>
    private void ApplyIdentity(Reservation reservation, string? number)
    {
        var value = string.IsNullOrWhiteSpace(number) ? null : number.Trim();
        if (value == PassportProtection.Reveal(_protector, reservation.PassportNumber)
            && (value == null || PassportProtection.IsEncrypted(reservation.PassportNumber) || _protector is not { IsConfigured: true }))
            return;
        reservation.PassportNumber = PassportProtection.Protect(_protector, value);
        reservation.IdentityDocumentType = reservation.PassportNumber == null ? null : IdentityTypeFor(value, null);
    }

    private GuestDocumentType? IdentityTypeFor(string? number, GuestDocumentType? given) =>
        _protector is not { IsConfigured: true } || string.IsNullOrWhiteSpace(number)
            ? null
            : given ?? (GuestIdentity.Infer(number) == GuestIdentity.TurkishIdentity
                ? GuestDocumentType.TurkishIdentity
                : GuestDocumentType.Passport);

    private static void ApplyEdit(Reservation reservation, ReservationEditDto dto, bool changedChildren)
    {
        reservation.RoomId = dto.RoomId;
        reservation.CheckInDate = dto.CheckInDate;
        reservation.CheckOutDate = dto.CheckOutDate;
        reservation.GuestName = dto.GuestName;
        reservation.GuestPhone = dto.GuestPhone;
        reservation.GuestEmail = dto.GuestEmail;
        reservation.GuestCount = dto.GuestCount;
        reservation.ChildCount = dto.ChildCount;
        if (dto.ChildAges is { Count: > 0 } || dto.ChildCount == 0 || changedChildren)
            reservation.ChildAges = ChildPolicy.FormatAges(dto.ChildAges);
        reservation.Source = dto.Source;
        reservation.PaymentMethod = dto.PaymentMethod;
        reservation.Status = dto.Status;
        reservation.Currency = dto.Currency;
        reservation.TotalPrice = dto.TotalPrice;
        // Heritage: alınan tutar formdan yazılmaz; tahsilat defterinden gelir (PaymentLedger).
        reservation.Notes = dto.Notes;
    }

    public async Task<(bool Success, string? Error)> UpdateStatusAsync(int id, ReservationStatus newStatus,
        ReservationStatusActor actor = ReservationStatusActor.Management, ReservationStatus? expectedCurrent = null)
    {
        var roomId = await CurrentRoomIdAsync(id);
        if (roomId == null)
            return (false, "Rezervasyon bulunamadı.");

        // Decided on the row re-read under its room lock, and only Status is written: a concurrent move or date change
        // is never undone, and the transition rules see the committed status (not the caller's earlier read).
        Reservation? changed = null;
        var outcome = await RoomAllocationLock.RunAsync<(bool Success, string? Error)>(_db, new[] { roomId.Value }, async () =>
        {
            var reservation = await LoadCurrentAsync(id);
            if (reservation == null)
                return (false, "Rezervasyon bulunamadı.");
            if (reservation.RoomId != roomId.Value)
                return (false, ChangedMeanwhile);
            if (expectedCurrent.HasValue && reservation.Status != expectedCurrent.Value && reservation.Status != newStatus)
                return (false, ChangedMeanwhile);
            if (reservation.Status == newStatus)
                return (true, null);
            if (reservation.Status == ReservationStatus.CheckedOut)
                return (false, "Çıkış yapıldı statüsündeki rezervasyonların durumu değiştirilemez.");
            if (actor == ReservationStatusActor.FrontDesk && !ReservationStatusTransitions.IsAllowedForFrontDesk(reservation.Status, newStatus))
                return (false, FrontDeskDenied);
            var statusError = StatusTransitionError(reservation.Status, newStatus, reservation.CheckInDate);
            if (statusError != null) return (false, statusError);

            // Re-activating a cancelled booking occupies the room again: the same checks as a new booking, in this same
            // locked operation. A room block is never passed over here; the authorized override stays the explicit
            // admin edit (UpdateReservationAsync with IsAdminOverride).
            if (!ReservationStatusRules.HoldsRoom(reservation.Status)
                && ReservationStatusRules.HoldsRoom(newStatus))
            {
                if (await _reservationRepository.HasConflictAsync(
                        reservation.RoomId, reservation.CheckInDate, reservation.CheckOutDate, reservation.Id))
                    return (false, reservation.Status == ReservationStatus.Cancelled
                        ? "Bu tarihlerde oda başka bir rezervasyonla dolu; iptal edilen rezervasyon yeniden etkinleştirilemez."
                        : "Boşalan gecelere başka bir rezervasyon alınmış; Gelmedi geri alınamaz.");
                if (await _blockedDateService.IsRoomBlockedAsync(reservation.RoomId, reservation.CheckInDate, reservation.CheckOutDate))
                    return (false, (reservation.Status == ReservationStatus.Cancelled
                        ? "Bu tarihlerde oda kapalı (bloke); iptal edilen rezervasyon durum değişikliğiyle yeniden etkinleştirilemez. "
                        : "Bu tarihlerde oda kapalı (bloke); Gelmedi geri alınamaz. ") +
                        "Blokajı kaldırın ya da yönetici olarak rezervasyonu düzenleme ekranından bilinçli şekilde kaydedin.");
            }

            reservation.Status = newStatus;
            var saved = await SaveTrackedAsync(reservation);
            if (saved.Success) changed = reservation;
            return saved;
        });
        if (!outcome.Success)
            return outcome;

        if (changed != null)
            InvalidateAvailabilityCache(changed.CheckInDate, changed.CheckOutDate, changed.RoomId);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var reservation = await _reservationRepository.GetByIdAsync(id);
        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.");

        // Heritage: tahsilat defterinde satırı olan rezervasyon (alınmış, iade edilmiş ya da geri alınmış para) kasa
        // geçmişi bozulmasın diye silinmez.
        if (await _db.PaymentEntries.AnyAsync(e => e.ReservationId == id))
            return (false, "Bu rezervasyonda tahsilat kaydı var. Kasa geçmişi bozulmasın diye silinemez; kayıt iptal durumunda kalabilir.");

        await _reservationRepository.DeleteAsync(reservation);
        InvalidateAvailabilityCache(reservation.CheckInDate, reservation.CheckOutDate, reservation.RoomId);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> SetInvoiceIssuedAsync(int id, bool issued)
    {
        var reservation = await LoadCurrentAsync(id);
        if (reservation == null) return (false, "Rezervasyon bulunamadı.");
        if (reservation.InvoiceIssued == issued) return (true, null);
        reservation.InvoiceIssued = issued;
        return await SaveTrackedAsync(reservation);
    }

    public async Task<(bool Success, string? Error)> MarkAsPaidAsync(int id, string? actor = null)
    {
        var reservation = await LoadCurrentAsync(id);
        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.");

        if (reservation.Status is ReservationStatus.Cancelled or ReservationStatus.NoShow)
            return (false, "Bu durumdaki rezervasyonun kalan bakiyesi topluca tahsil edilemez; gerekiyorsa detaydan tutar girin.");
        if (reservation.PaidAmount >= reservation.TotalPrice)
            return (false, "Bu rezervasyonun ödemesi zaten tamamlanmış görünüyor.");

        // Heritage: kalan tutar rezervasyonun yöntemiyle tahsilat satırı olarak deftere yazılır. Araya giren bir ödeme
        // PaidAmount eşzamanlılık belirteciyle yakalanır, üzerine yazılmaz.
        PaymentLedger.Record(_db, reservation, reservation.TotalPrice - reservation.PaidAmount, PaymentEntryKind.Collection,
            reservation.PaymentMethod, actor, note: "Ödendi olarak işaretlendi (kalan tutar)");
        return await SaveTrackedAsync(reservation);
    }

    private const string ChangedMeanwhile =
        "Rezervasyon bu sırada başka bir işlemle değişti (ör. oda/tarih taşındı veya durumu güncellendi). " +
        "Sayfayı yenileyip tekrar deneyin; eski bilgiler üzerine yazılmadı.";

    private string? StatusTransitionError(ReservationStatus from, ReservationStatus to, DateTime checkInDate)
    {
        if (!Enum.IsDefined(to)) return "Geçersiz rezervasyon durumu.";
        var today = _tenant?.IsResolved == true
            ? TenantTimeZone.NowIn(_tenant.Tenant.TimeZoneId).Date : DateTime.Today;
        if (to == ReservationStatus.NoShow)
            return ReservationStatusRules.NoShowError(from, checkInDate, today);
        if (to == ReservationStatus.CheckedIn)
            return ReservationStatusRules.CheckInError(checkInDate, today);
        if (from == ReservationStatus.NoShow && to == ReservationStatus.CheckedOut)
            return "Gelmedi işaretli rezervasyonda çıkış yapılamaz. Misafir geldiyse önce giriş yapın.";
        if (from == ReservationStatus.NoShow && to == ReservationStatus.Cancelled)
            return "Gelmedi işaretli rezervasyon iptal edilemez; önce Gelmedi durumunu geri alın.";
        return null;
    }

    private const string FrontDeskDenied =
        "Bu durum değişikliği için yetkiniz yok; personel yalnız onaylı rezervasyonda giriş, " +
        "onaylı veya girişi yapılmış rezervasyonda çıkış yapabilir.";

    // Row version for optimistic edits: the last save timestamp. PostgreSQL keeps microseconds, .NET 100 ns ticks, so
    // two readings of one save can differ below a microsecond; two saves of a row are never that close.
    public static long VersionOf(Reservation reservation) => (reservation.UpdatedAt ?? reservation.CreatedAt).Ticks;
    private static bool SameVersion(long expected, Reservation current) =>
        Math.Abs(VersionOf(current) - expected) < TimeSpan.TicksPerMicrosecond;

    private Task<int?> CurrentRoomIdAsync(int id) =>
        _db.Reservations.AsNoTracking().Where(r => r.Id == id).Select(r => (int?)r.RoomId).FirstOrDefaultAsync();

    // The committed row. A copy already tracked in this request (e.g. the controller's earlier read) is reloaded, so a
    // decision taken under the room lock never uses a snapshot from before the lock.
    private async Task<Reservation?> LoadCurrentAsync(int id)
    {
        var tracked = _db.Reservations.Local.FirstOrDefault(r => r.Id == id);
        if (tracked == null)
            return await _db.Reservations.FirstOrDefaultAsync(r => r.Id == id);
        var entry = _db.Entry(tracked);
        await entry.ReloadAsync();
        return entry.State == EntityState.Detached ? null : tracked;
    }

    // Saves only the columns changed on the tracked row. Status, PaidAmount and TotalPrice are concurrency tokens, so a
    // writer outside the room lock (payment callback, expiry job, OTA) that changed one of them in between makes this
    // save fail with a clear message instead of overwriting it; the refused change is dropped from the context.
    private async Task<(bool Success, string? Error)> SaveTrackedAsync(Reservation reservation)
    {
        try
        {
            await _reservationRepository.UpdateAsync(reservation);
            return (true, null);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Kaydedilemeyen defter satırı sonraki bir kayıtla yazılmasın.
            foreach (var pending in _db.ChangeTracker.Entries<PaymentEntry>().Where(e => e.State == EntityState.Added).ToList())
                pending.State = EntityState.Detached;
            await _db.Entry(reservation).ReloadAsync();
            return (false, ChangedMeanwhile);
        }
    }

    private void InvalidateAvailabilityCache(DateTime checkIn, DateTime checkOut, int? roomId = null)
    {
        var month = new DateTime(checkIn.Year, checkIn.Month, 1);
        var end = new DateTime(checkOut.Year, checkOut.Month, 1);
        while (month <= end)
        {
            _cache.Remove($"availability_overview_{month.Year}_{month.Month}");
            _cache.Remove($"public_availability_grid_{month.Year}_{month.Month}");
            if (roomId.HasValue)
                _cache.Remove($"public_room_calendar_{roomId}_{month.Year}_{month.Month}");
            month = month.AddMonths(1);
        }
    }
}
