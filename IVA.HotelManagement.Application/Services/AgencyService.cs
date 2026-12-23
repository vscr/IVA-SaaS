using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public partial class AgencyService : IAgencyService
{
    private readonly ApplicationDbContext _context;
    private readonly IBlockedDateService _blockedDateService;
    private readonly TimeProvider _clock;

    public AgencyService(ApplicationDbContext context, IBlockedDateService blockedDateService, TimeProvider? clock = null)
    {
        _context = context;
        _blockedDateService = blockedDateService;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<List<AgencyDto>> GetAllAsync()
    {
        return await _context.Agencies
            .Include(a => a.RoomPrices).ThenInclude(rp => rp.Room)
            .Include(a => a.Users)
            .OrderBy(a => a.Name)
            .Select(a => MapToDto(a))
            .ToListAsync();
    }

    public async Task<AgencyDto?> GetByIdAsync(int id)
    {
        var agency = await _context.Agencies
            .Include(a => a.RoomPrices).ThenInclude(rp => rp.Room)
            .Include(a => a.Users)
            .FirstOrDefaultAsync(a => a.Id == id);

        return agency == null ? null : MapToDto(agency);
    }

    public async Task<(bool Success, string? Error)> CreateAsync(AgencyCreateDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 200)
            return (false, "Acente adı 1–200 karakter olmalıdır.");

        var agency = new Agency
        {
            Name = dto.Name.Trim(),
            IsActive = dto.IsActive,
            CanCreateConfirmedReservations = dto.CanCreateConfirmedReservations,
            Notes = dto.Notes?.Trim()
        };

        _context.Agencies.Add(agency);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public Task<(bool Success, string? Error)> UpdateAsync(int id, AgencyCreateDto dto) =>
        AgencyAccessLock.RunAsync(_context, id, () => UpdateCoreAsync(id, dto));

    private async Task<(bool Success, string? Error)> UpdateCoreAsync(int id, AgencyCreateDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name) || dto.Name.Trim().Length > 200) return (false, "Acente adı 1–200 karakter olmalıdır.");
        var agency = await _context.Agencies.FindAsync(id);
        if (agency == null)
            return (false, "Acente bulunamadı.");

        await _context.Entry(agency).ReloadAsync();
        if (_context.Entry(agency).State == EntityState.Detached) return (false, "Acente bulunamadı.");
        agency.Name = dto.Name.Trim();
        if (agency.IsActive != dto.IsActive)
            foreach (var user in await _context.AgencyUsers.Where(u => u.AgencyId == id).ToListAsync())
                user.SecurityStamp = Guid.NewGuid().ToString("N");
        agency.IsActive = dto.IsActive;
        agency.CanCreateConfirmedReservations = dto.CanCreateConfirmedReservations;
        agency.Notes = dto.Notes?.Trim();

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public Task<(bool Success, string? Error)> DeleteAsync(int id) =>
        AgencyAccessLock.RunAsync(_context, id, () => DeleteCoreAsync(id));

    private async Task<(bool Success, string? Error)> DeleteCoreAsync(int id)
    {
        var agency = await _context.Agencies.FindAsync(id);
        if (agency == null)
            return (false, "Acente bulunamadı.");

        // Acente A-a: rezervasyonu olan acente silinmez (ekstre, bakiye ve rezervasyonun acentesi kaybolmasın);
        // panel bu durumda yalnız "Pasife al" sunar. Rezervasyonsuz acentenin kullanıcıları ve fiyatları birlikte silinir.
        if (await _context.Reservations.AnyAsync(r => r.AgencyId == id))
            return (false, "Bu acentenin rezervasyonları var; silinemez. Acenteyi pasife alabilirsiniz.");
        _context.Agencies.Remove(agency);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> SetRoomPriceAsync(int agencyId, int roomId, decimal price)
    {
        if (price < 0)
            return (false, "Fiyat 0'dan küçük olamaz.");

        var existing = await _context.AgencyRoomPrices
            .FirstOrDefaultAsync(p => p.AgencyId == agencyId && p.RoomId == roomId);

        if (existing != null)
        {
            existing.PricePerNight = price;
        }
        else
        {
            _context.AgencyRoomPrices.Add(new AgencyRoomPrice
            {
                AgencyId = agencyId,
                RoomId = roomId,
                PricePerNight = price
            });
        }

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> RemoveRoomPriceAsync(int agencyId, int roomId)
    {
        var existing = await _context.AgencyRoomPrices
            .FirstOrDefaultAsync(p => p.AgencyId == agencyId && p.RoomId == roomId);

        if (existing == null)
            return (false, "Fiyat kaydı bulunamadı.");

        _context.AgencyRoomPrices.Remove(existing);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public Task<(bool Success, string? Error, int? ReservationId, bool AutoConfirmed)> CreateReservationAsync(
        int agencyId, AgencyReservationCreateDto dto, string? agentName, string? agentPhone) =>
        AgencyAccessLock.RunAsync(_context, agencyId, () => CreateReservationCoreAsync(agencyId, dto, agentName, agentPhone));

    private async Task<(bool Success, string? Error, int? ReservationId, bool AutoConfirmed)> CreateReservationCoreAsync(
        int agencyId, AgencyReservationCreateDto dto, string? agentName, string? agentPhone)
    {
        var agency = await _context.Agencies.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agencyId && a.IsActive);

        if (agency == null)
            return (false, "Acente bulunamadı.", null, false);

        // ⚠️ Eskiden burada GuestName için null/boş kontrolü yoktu — dto.GuestName null
        // gelirse (create formunda "required" eksikti, boş POST veya null JSON değeri
        // ile) aşağıdaki .Trim() çağrısı NullReferenceException fırlatıyordu.
        if (string.IsNullOrWhiteSpace(dto.GuestName))
            return (false, "Misafir adı zorunludur.", null, false);

        var room = await _context.Rooms.FirstOrDefaultAsync(r => r.Id == dto.RoomId && r.IsActive);
        if (room == null)
            return (false, "Oda bulunamadı.", null, false);

        if (dto.CheckOutDate <= dto.CheckInDate)
            return (false, "Çıkış tarihi giriş tarihinden sonra olmalıdır.", null, false);

        if (dto.CheckInDate < DateTime.Today)
            return (false, "Giriş tarihi geçmişte olamaz.", null, false);

        if (dto.GuestCount < 1 || dto.GuestCount > room.Capacity)
            return (false, $"Bu oda maksimum {room.Capacity} kişiliktir.", null, false);
        if (dto.ChildCount < 0 || dto.ChildCount > room.MaxChildren)
            return (false, room.MaxChildren == 0 ? "Bu odaya çocuk eklenemez." : $"Bu odaya en fazla {room.MaxChildren} çocuk eklenebilir.", null, false);
        var ageError = (await ChildPolicyLoader.LoadAsync(_context)).ValidateAgesTr(dto.ChildAges, dto.ChildCount);
        if (ageError != null) return (false, ageError, null, false);

        // Same tenant+room allocation lock as website/admin/Channex writes: re-check and insert are atomic.
        return await RoomAllocationLock.RunAsync<(bool Success, string? Error, int? ReservationId, bool AutoConfirmed)>(_context, new[] { dto.RoomId }, async () =>
        {
            var hasConflict = await _context.Reservations.AnyAsync(r =>
                r.RoomId == dto.RoomId &&
                r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow &&
                r.CheckInDate < dto.CheckOutDate &&
                r.CheckOutDate > dto.CheckInDate);

            if (hasConflict)
                return (false, "Seçilen tarihler için bu oda müsait değil.", null, false);

            // NOT: Daha önce burada blocked-date (manuel kapatma / Airbnb-Booking senkronu) hiç
            // kontrol edilmiyordu — sadece Reservation çakışmasına bakılıyordu. Bu eksik giderildi.
            var isBlocked = await _blockedDateService.IsRoomBlockedAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate);
            if (isBlocked)
                return (false, "Seçilen tarihler için bu oda müsait değil.", null, false);

            // Heritage: acente kalış kurallarını (satış durdurma, giriş/çıkış kapalı gün, en az/en çok gece) misafir gibi zorunlu uygular.
            if (await StayRuleErrorAsync(room, dto.CheckInDate, dto.CheckOutDate) is { } stayError)
                return (false, stayError, null, false);

            var quote = await CalculatePriceAsync(agencyId, dto.RoomId, dto.CheckInDate, dto.CheckOutDate, dto.GuestCount, dto.RatePlanId);
            if (!quote.Success) return (false, quote.Error, null, false);
            var reservation = BuildAgencyReservation(agency, dto, agentName, agentPhone, quote.Selected!);
            _context.Reservations.Add(reservation);
            await _context.SaveChangesAsync();

            return (true, null, reservation.Id, agency.CanCreateConfirmedReservations);
        });
    }

    // Acente portalı Türkçe: çeviri anahtarı yerine Türkçe metin.
    private async Task<string?> StayRuleErrorAsync(Room room, DateTime checkIn, DateTime checkOut) =>
        StayRules.GuestError(await new StayRuleService(_context).CheckAsync(room.Id, checkIn, checkOut), room.Name, (_, turkish) => turkish);

    private static Reservation BuildAgencyReservation(
        Agency agency, AgencyReservationCreateDto dto, string? agentName, string? agentPhone, AgencyPriceOption price)
    {

        var agentInfo = !string.IsNullOrWhiteSpace(agentName)
            ? $"{agentName}{(string.IsNullOrWhiteSpace(agentPhone) ? "" : $" ({agentPhone})")}"
            : null;

        var noteHeader = agentInfo != null
            ? $"Acente rezervasyonu: {agency.Name} — Yapan: {agentInfo}"
            : $"Acente rezervasyonu: {agency.Name}";

        return new Reservation
        {
            RoomId = dto.RoomId,
            AgencyId = agency.Id,
            CheckInDate = dto.CheckInDate,
            CheckOutDate = dto.CheckOutDate,
            GuestName = dto.GuestName.Trim(),
            GuestPhone = string.Empty,
            GuestEmail = string.Empty,
            GuestCount = dto.GuestCount,
            ChildCount = dto.ChildCount,
            ChildAges = ChildPolicy.FormatAges(dto.ChildAges),
            Source = ReservationSources.Agency,
            PaymentMethod = PaymentMethods.Cash,
            // Permission is read under the agency gate, never from the portal form.
            Status = agency.CanCreateConfirmedReservations ? ReservationStatus.Confirmed : ReservationStatus.Pending,
            Currency = "TL",
            TotalPrice = price.Total,
            RatePlanName = price.RatePlanName,
            BoardType = price.BoardType,
            PaidAmount = 0,
            BreakfastIncluded = BoardTypes.IncludesBreakfast(price.BoardType),
            Notes = string.IsNullOrWhiteSpace(dto.Notes)
                ? noteHeader
                : $"{noteHeader} — {dto.Notes.Trim()}"
        };
    }

    public async Task<(bool Success, string? Error)> CancelReservationAsync(int agencyId, int reservationId)
    {
        var reservation = await _context.Reservations
            .FirstOrDefaultAsync(r => r.Id == reservationId && r.AgencyId == agencyId);

        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.");

        if (reservation.Status == ReservationStatus.Cancelled)
            return (false, "Bu rezervasyon zaten iptal edilmiş.");

        if (reservation.Status is ReservationStatus.CheckedIn or ReservationStatus.CheckedOut or ReservationStatus.NoShow)
            return (false, "Giriş yapılmış veya tamamlanmış bir rezervasyon iptal edilemez. Lütfen otelle iletişime geçin.");

        reservation.Status = ReservationStatus.Cancelled;
        // The cancellation and its notification commit together. Retries of an already cancelled request
        // return above, so they cannot enqueue another event.
        var key = $"agency-cancel:{reservation.Id}:{Guid.NewGuid():N}";
        new NotificationOutboxService(_context).Enqueue(NotificationOutboxKind.AgencyCancellation,
            key, new AgencyCancellationPayload(reservation.Id));
        var saved = await SaveChangedAsync(reservation);
        if (!saved.Success)
        {
            var queued = _context.ChangeTracker.Entries<NotificationOutbox>()
                .SingleOrDefault(e => e.Entity.IdempotencyKey == key);
            if (queued != null) queued.State = EntityState.Detached;
        }
        return saved;
    }

    private const string ChangedMeanwhile =
        "Rezervasyon bu sırada değişti (ör. otel tarafından taşındı, iptal edildi veya giriş yapıldı). Sayfayı yenileyip tekrar deneyin.";

    // Only changed columns are written (tracked row). Status is a concurrency token: a change made by the hotel in
    // between makes the save fail with a clear message instead of overwriting it; the refused change is dropped.
    private async Task<(bool Success, string? Error)> SaveChangedAsync(Reservation reservation)
    {
        try
        {
            await _context.SaveChangesAsync();
            return (true, null);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _context.Entry(reservation).ReloadAsync();
            return (false, ChangedMeanwhile);
        }
    }

    public Task<(bool Success, string? Error, bool AutoConfirmed)> UpdateReservationAsync(
        int agencyId, int reservationId, AgencyReservationUpdateDto dto) =>
        AgencyAccessLock.RunAsync(_context, agencyId, () => UpdateReservationCoreAsync(agencyId, reservationId, dto));

    private async Task<(bool Success, string? Error, bool AutoConfirmed)> UpdateReservationCoreAsync(
        int agencyId, int reservationId, AgencyReservationUpdateDto dto)
    {
        var agency = await _context.Agencies.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agencyId && a.IsActive);
        if (agency == null) return (false, "Acente bulunamadı.", false);
        var reservation = await _context.Reservations
            .FirstOrDefaultAsync(r => r.Id == reservationId && r.AgencyId == agencyId);

        if (reservation == null)
            return (false, "Rezervasyon bulunamadı.", false);

        if (reservation.Status is ReservationStatus.Cancelled or ReservationStatus.CheckedIn or ReservationStatus.CheckedOut or ReservationStatus.NoShow)
            return (false, "Bu durumdaki bir rezervasyon güncellenemez.", false);

        if (string.IsNullOrWhiteSpace(dto.GuestName))
            return (false, "Misafir adı zorunludur.", false);

        var room = await _context.Rooms.FirstOrDefaultAsync(r => r.Id == dto.RoomId && r.IsActive);
        if (room == null)
            return (false, "Oda bulunamadı.", false);

        if (dto.CheckOutDate <= dto.CheckInDate)
            return (false, "Çıkış tarihi giriş tarihinden sonra olmalıdır.", false);

        if (dto.CheckInDate < DateTime.Today)
            return (false, "Giriş tarihi geçmişte olamaz.", false);

        if (dto.GuestCount < 1 || dto.GuestCount > room.Capacity)
            return (false, $"Bu oda maksimum {room.Capacity} kişiliktir.", false);
        if (dto.ChildCount < 0 || dto.ChildCount > room.MaxChildren)
            return (false, room.MaxChildren == 0 ? "Bu odaya çocuk eklenemez." : $"Bu odaya en fazla {room.MaxChildren} çocuk eklenebilir.", false);
        var ageError = (await ChildPolicyLoader.LoadAsync(_context)).ValidateAgesTr(dto.ChildAges, dto.ChildCount,
            allowMissing: reservation.ChildAges == null && dto.ChildCount == reservation.ChildCount);
        if (ageError != null) return (false, ageError, false);

        // Old and new room are locked (ascending); the re-check and the move/date change are atomic.
        var lockedRoomId = reservation.RoomId;
        return await RoomAllocationLock.RunAsync<(bool Success, string? Error, bool AutoConfirmed)>(_context, new[] { lockedRoomId, dto.RoomId }, async () =>
        {
            // Decide on the committed row: the hotel may have moved, cancelled or checked in this booking meanwhile.
            await _context.Entry(reservation).ReloadAsync();
            if (_context.Entry(reservation).State == EntityState.Detached)
                return (false, "Rezervasyon bulunamadı.", false);
            if (reservation.RoomId != lockedRoomId
                || reservation.Status is ReservationStatus.Cancelled or ReservationStatus.CheckedIn or ReservationStatus.CheckedOut or ReservationStatus.NoShow)
                return (false, ChangedMeanwhile, false);

            // Müsaitlik kontrolü — kendi rezervasyonu hariç tutulur, aksi halde
            // kendi tarihiyle çakışıyor diye hep reddedilirdi.
            var hasConflict = await _context.Reservations.AnyAsync(r =>
                r.Id != reservationId &&
                r.RoomId == dto.RoomId &&
                r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow &&
                r.CheckInDate < dto.CheckOutDate &&
                r.CheckOutDate > dto.CheckInDate);

            if (hasConflict)
                return (false, "Seçilen tarihler için bu oda müsait değil.", false);

            var isBlocked = await _blockedDateService.IsRoomBlockedAsync(dto.RoomId, dto.CheckInDate, dto.CheckOutDate);
            if (isBlocked)
                return (false, "Seçilen tarihler için bu oda müsait değil.", false);

            // Oda ya da tarih değiştiyse kalış kuralları yeniden denetlenir (değişmeyen konaklama sonradan konan kuralla reddedilmez).
            if ((reservation.RoomId != dto.RoomId || reservation.CheckInDate.Date != dto.CheckInDate.Date
                    || reservation.CheckOutDate.Date != dto.CheckOutDate.Date)
                && await StayRuleErrorAsync(room, dto.CheckInDate, dto.CheckOutDate) is { } stayError)
                return (false, stayError, false);

            var quote = await CalculatePriceAsync(agencyId, dto.RoomId, dto.CheckInDate, dto.CheckOutDate, dto.GuestCount, dto.RatePlanId);
            if (!quote.Success) return (false, quote.Error, false);
            var selected = quote.Selected!;
            // Name/note-only edits keep stored prices and legacy board labels.
            var selectionChanged = dto.RatePlanId.HasValue || reservation.RatePlanName != selected.RatePlanName;
            var pricingChanged = reservation.RoomId != dto.RoomId || reservation.CheckInDate != dto.CheckInDate
                || reservation.CheckOutDate != dto.CheckOutDate || reservation.GuestCount != dto.GuestCount || selectionChanged;
            var totalPrice = pricingChanged ? selected.Total : reservation.TotalPrice;

            reservation.RoomId = dto.RoomId;
            reservation.CheckInDate = dto.CheckInDate;
            reservation.CheckOutDate = dto.CheckOutDate;
            reservation.GuestName = dto.GuestName.Trim();
            reservation.GuestCount = dto.GuestCount;
            reservation.ChildCount = dto.ChildCount;
            if (dto.ChildAges is { Count: > 0 } || dto.ChildCount == 0)
                reservation.ChildAges = ChildPolicy.FormatAges(dto.ChildAges);
            if (pricingChanged)
            {
                reservation.RatePlanName = selected.RatePlanName;
                reservation.BoardType = selected.BoardType;
                reservation.BreakfastIncluded = BoardTypes.IncludesBreakfast(selected.BoardType);
            }
            reservation.TotalPrice = totalPrice;
            if (!string.IsNullOrWhiteSpace(dto.Notes))
                reservation.Notes = $"Acente güncellemesi — {dto.Notes.Trim()}";

            reservation.Status = agency.CanCreateConfirmedReservations ? ReservationStatus.Confirmed : ReservationStatus.Pending;
            var saved = await SaveChangedAsync(reservation);
            return (saved.Success, saved.Error, saved.Success && agency.CanCreateConfirmedReservations);
        });
    }

    public async Task<List<AgencyReservationListDto>> GetReservationsAsync(int agencyId, bool includeCancelled = false)
    {
        return await _context.Reservations
            .AsNoTracking()
            .Where(r => r.AgencyId == agencyId && (includeCancelled || r.Status != ReservationStatus.Cancelled))
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new AgencyReservationListDto
            {
                Id = r.Id,
                RoomId = r.RoomId,
                RoomName = r.Room.Name,
                RoomCode = r.Room.RoomCode,
                GuestName = r.GuestName,
                GuestCount = r.GuestCount,
                ChildCount = r.ChildCount,
                ChildAges = r.ChildAges,
                CheckInDate = r.CheckInDate,
                CheckOutDate = r.CheckOutDate,
                NightCount = (r.CheckOutDate - r.CheckInDate).Days,
                TotalPrice = r.TotalPrice,
                PaidAmount = r.PaidAmount,
                BreakfastIncluded = r.BreakfastIncluded,
                BoardType = r.BoardType, RatePlanName = r.RatePlanName,
                Status = r.Status.ToString(),
                CreatedAt = r.CreatedAt
            })
            .ToListAsync();
    }

    public async Task<AgencyPriceQuote> CalculatePriceAsync(
        int agencyId, int roomId, DateTime checkIn, DateTime checkOut,
        int guestCount, int? ratePlanId)
    {
        if (!await _context.Agencies.AsNoTracking().AnyAsync(a => a.Id == agencyId && a.IsActive))
            return AgencyPriceQuote.Fail("Acente bulunamadı.");
        var room = await _context.Rooms.AsNoTracking().SingleOrDefaultAsync(r => r.Id == roomId && r.IsActive);
        if (room == null) return AgencyPriceQuote.Fail("Oda bulunamadı.");
        var nights = (checkOut.Date - checkIn.Date).Days;
        if (nights <= 0 || guestCount < 1 || guestCount > room.Capacity)
            return AgencyPriceQuote.Fail("Tarihleri ve kişi sayısını kontrol edin.");

        var plans = await RatePlanOffers.OrderedActive(_context.RatePlans.AsNoTracking())
            .Select(p => new ActiveRatePlan(p.Id, p.Name, p.Name, p.AdjustmentPercent, p.NonRefundable, p.BoardType, p.IncludesNote))
            .ToListAsync();
        var available = RatePlanOffers.Options(plans, room.PriceIncludesBreakfast, refundableOnly: true).ToList();
        if (ratePlanId.HasValue && !available.Any(p => p.Plan?.Id == ratePlanId))
            return AgencyPriceQuote.Fail("Seçilen fiyat seçeneği artık sunulmuyor. Lütfen yeniden seçin.");

        var nightly = await _context.AgencyRoomPrices.AsNoTracking()
            .Where(p => p.AgencyId == agencyId && p.RoomId == roomId)
            .Select(p => (decimal?)p.PricePerNight).SingleOrDefaultAsync() ?? room.BasePrice;
        var standard = nightly * nights;
        var options = available.Select(o => new AgencyPriceOption(o.Plan?.Id, o.Plan?.Name, o.Board,
            RatePlanPricing.Apply(standard, o.Plan?.AdjustmentPercent ?? 0))).ToList();
        return new(options.Single(p => p.RatePlanId == ratePlanId), options);
    }

    private static AgencyDto MapToDto(Agency a) => new()
    {
        Id = a.Id,
        Name = a.Name,
        IsActive = a.IsActive,
        CanCreateConfirmedReservations = a.CanCreateConfirmedReservations,
        LastLoginAt = a.LastLoginAt,
        Notes = a.Notes,
        Users = a.Users.Select(u => new AgencyUserDto
        {
            Id = u.Id,
            AgencyId = u.AgencyId,
            Name = u.Name,
            Phone = u.Phone,
            IsActive = u.IsActive,
            HasPassword = u.PasswordHash != null
        }).ToList(),
        RoomPrices = a.RoomPrices.Select(rp => new AgencyRoomPriceDto
        {
            Id = rp.Id,
            AgencyId = rp.AgencyId,
            RoomId = rp.RoomId,
            RoomName = rp.Room?.Name ?? "",
            RoomCode = rp.Room?.RoomCode ?? "",
            PricePerNight = rp.PricePerNight
        }).ToList()
    };
}
