using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Application.Services;

public class CalendarService : ICalendarService
{
    private readonly ApplicationDbContext _context;
    private readonly TenantMemoryCache _cache;

    public CalendarService(ApplicationDbContext context, TenantMemoryCache cache)
    {
        _context = context;
        _cache = cache;
    }

    public async Task<CalendarMonthDto> GetAdminMonthCalendarAsync(int year, int month)
    {
        var rooms = await _context.Rooms
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomCode)
            .ToListAsync();

        var result = new CalendarMonthDto
        {
            Year = year,
            Month = month,
            MonthName = new DateTime(year, month, 1).ToString("MMMM yyyy",
                new System.Globalization.CultureInfo("tr-TR"))
        };

        foreach (var room in rooms)
        {
            var roomCalendar = await BuildRoomCalendarAsync(room, year, month, isAdmin: true);
            result.Rooms.Add(roomCalendar);
        }

        return result;
    }

    public async Task<CalendarRoomMonthDto> GetPublicRoomCalendarAsync(int roomId, int year, int month)
    {
        var cacheKey = $"public_room_calendar_{roomId}_{year}_{month}";

        var room = await _context.Rooms
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == roomId && r.IsActive);

        if (room == null)
            return new CalendarRoomMonthDto { RoomId = roomId };

        if (_cache.TryGetValue(cacheKey, out CalendarRoomMonthDto? cached) && cached != null)
        {
            // Occupancy is cached by immutable room ID; the displayed code can change meanwhile.
            cached.RoomCode = room.RoomCode;
            return cached;
        }

        var firstDay = new DateTime(year, month, 1);
        var lastDay = firstDay.AddMonths(1);
        var daysInMonth = (lastDay - firstDay).Days;

        var reservations = await _context.Reservations
            .AsNoTracking()
            .Where(r => r.RoomId == roomId
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckInDate < lastDay
                     // Ayın 1'inde çıkış da gösterilir (çıkış günü dolu sayılmaz).
                     && r.CheckOutDate >= firstDay)
            .Select(r => new { r.CheckInDate, r.CheckOutDate })
            .ToListAsync();

        var blockedDates = await _context.BlockedDates
            .AsNoTracking()
            .Where(b => b.RoomId == roomId
                     && b.StartDate < lastDay
                     && b.EndDate > firstDay)
            .Select(b => new { b.StartDate, b.EndDate })
            .ToListAsync();

        var pricings = await _context.RoomPricings
            .AsNoTracking()
            .Where(p => p.RoomId == roomId
                     && p.StartDate <= lastDay
                     && p.EndDate >= firstDay)
            .Select(p => new { p.StartDate, p.EndDate, p.Price, p.SeasonName })
            .ToListAsync();

        // Satışı durdurulan geceler misafire kapalı görünür (StayRules; yazımlar bu önbelleği temizler).
        var stopSell = (await _context.StayDayClosures
            .AsNoTracking()
            .Where(c => c.RoomId == roomId && c.StopSell && c.Date >= firstDay && c.Date < lastDay)
            .Select(c => c.Date)
            .ToListAsync())
            .Select(d => d.Date).ToHashSet();

        var roomCalendar = new CalendarRoomMonthDto
        {
            RoomId = room.Id,
            RoomName = room.Name,
            RoomCode = room.RoomCode,
            Capacity = room.Capacity,
            BasePrice = room.BasePrice,
            TotalDays = daysInMonth
        };

        int occupiedCount = 0;

        for (int day = 1; day <= daysInMonth; day++)
        {
            var date = new DateTime(year, month, day);
            var nextDate = date.AddDays(1);

            var dayDto = new CalendarDayDto { Date = date };

            // Fiyat
            var pricing = pricings.FirstOrDefault(p => p.StartDate <= date && p.EndDate >= date);
            dayDto.Price = pricing?.Price ?? room.BasePrice;
            dayDto.SeasonName = pricing?.SeasonName;
            dayDto.IsSeasonal = pricing != null;

            // Bloke kontrolü
            var isBlocked = blockedDates.Any(b => b.StartDate < nextDate && b.EndDate > date);
            if (isBlocked)
            {
                dayDto.Status = "blocked";
                occupiedCount++;
                roomCalendar.Days.Add(dayDto);
                continue;
            }

            // Rezervasyon kontrolü (satışı durdurulan boş gece aşağıda kapalı görünür)
            var hasCheckIn = reservations.Any(r => r.CheckInDate.Date == date);
            var hasCheckOut = reservations.Any(r => r.CheckOutDate.Date == date);
            var hasStay = reservations.Any(r => r.CheckInDate.Date < date && r.CheckOutDate.Date > date);

            if (hasCheckIn && hasCheckOut)
            {
                dayDto.Status = "checkin-checkout";
                occupiedCount++;
            }
            else if (hasCheckIn)
            {
                dayDto.Status = "checkin";
                occupiedCount++;
            }
            else if (hasCheckOut)
            {
                dayDto.Status = "checkout";
            }
            else if (hasStay)
            {
                dayDto.Status = "occupied";
                occupiedCount++;
            }
            else if (stopSell.Contains(date))
            {
                dayDto.Status = "blocked";
            }
            else
            {
                dayDto.Status = "available";
            }

            roomCalendar.Days.Add(dayDto);
        }

        roomCalendar.OccupiedDays = occupiedCount;

        _cache.Set(cacheKey, roomCalendar, TimeSpan.FromMinutes(5));

        return roomCalendar;
    }

    private async Task<CalendarRoomMonthDto> BuildRoomCalendarAsync(
      Room room, int year, int month, bool isAdmin)
    {
        var firstDay = new DateTime(year, month, 1);
        var lastDay = firstDay.AddMonths(1).AddDays(-1);
        var daysInMonth = lastDay.Day;

        // Bu aydaki rezervasyonları getir
        var reservations = await _context.Reservations
            .Where(r => r.RoomId == room.Id
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckInDate < lastDay.AddDays(1)
                     // Ayın 1'inde çıkış da gösterilir (çıkış günü dolu sayılmaz).
                     && r.CheckOutDate >= firstDay)
            .OrderBy(r => r.CheckInDate)
            .ToListAsync();

        // Bu aydaki bloke günleri getir
        var blockedDates = await _context.BlockedDates
            .Where(b => b.RoomId == room.Id
                     && b.StartDate < lastDay.AddDays(1)
                     && b.EndDate > firstDay)
            .ToListAsync();

        // Fiyatlandırmaları getir
        var pricings = await _context.RoomPricings
            .Where(p => p.RoomId == room.Id
                     && p.StartDate <= lastDay
                     && p.EndDate >= firstDay)
            .ToListAsync();

        var roomCalendar = new CalendarRoomMonthDto
        {
            RoomId = room.Id,
            RoomName = room.Name,
            RoomCode = room.RoomCode,
            Capacity = room.Capacity,
            BasePrice = room.BasePrice,
            TotalDays = daysInMonth
        };

        int occupiedCount = 0;

        for (int day = 1; day <= daysInMonth; day++)
        {
            var date = new DateTime(year, month, day);
            var dayDto = new CalendarDayDto { Date = date };

            // Fiyat bilgisi
            var pricing = pricings.FirstOrDefault(p =>
                p.StartDate <= date && p.EndDate >= date);

            dayDto.Price = pricing?.Price ?? room.BasePrice;
            dayDto.SeasonName = pricing?.SeasonName;
            dayDto.IsSeasonal = pricing != null;

            // ===== BLOKE GÜN KONTROLÜ (rezervasyondan önce) =====
            var isBlocked = blockedDates.Any(b =>
                b.StartDate.Date <= date.Date && b.EndDate.Date > date.Date);

            if (isBlocked)
            {
                dayDto.Status = "blocked";
                occupiedCount++;
                if (isAdmin)
                {
                    var blockedDate = blockedDates.First(b => b.StartDate.Date <= date.Date && b.EndDate.Date > date.Date);
                    dayDto.BlockedSource = blockedDate.Source;
                    dayDto.BlockedStartDate = blockedDate.StartDate;
                    dayDto.BlockedEndDate = blockedDate.EndDate;

                    if (blockedDate.Source == "Airbnb")
                    {
                        dayDto.GuestName = "Airbnb - Kapalı";

                        // Aynı tarihteki Airbnb rezervasyonunun Notes alanından URL'i al
                        // (URL BlockedDates.Notes'ta değil, Reservations.Notes'ta tutuluyor)
                        var airbnbRes = reservations.FirstOrDefault(r =>
                            r.Source == ReservationSources.Airbnb &&
                            r.CheckInDate.Date <= date.Date &&
                            r.CheckOutDate.Date > date.Date);

                        if (airbnbRes != null)
                        {
                            dayDto.ReservationId = airbnbRes.Id;
                            dayDto.GuestName = airbnbRes.GuestName;
                            dayDto.NightCount = airbnbRes.NightCount;
                            dayDto.ReservationStatus = airbnbRes.Status.ToString();
                            dayDto.Price = CalculateReservationNightlyPrice(airbnbRes);

                            if (!string.IsNullOrEmpty(airbnbRes.Notes))
                            {
                                var match = System.Text.RegularExpressions.Regex.Match(
                                    airbnbRes.Notes, @"https?://\S+");
                                if (match.Success)
                                    dayDto.ExternalUrl = match.Value.TrimEnd('.', ',', ')', ']');
                            }
                        }
                    }
                    else if (blockedDate.Source == "Booking")
                        dayDto.GuestName = "Booking - Kapalı";
                    else
                        dayDto.GuestName = "Kapalı";

                    // Aynı tarihte manuel eklenmiş Booking rezervasyonu var mı?
                    // (Admin, Booking Extranet'ten bakıp elle girdiyse "Rezervasyonu Gör" aktif olsun)
                    if (blockedDate.Source == "Booking")
                    {
                        var manualBookingRes = reservations.FirstOrDefault(r =>
                            r.Source == Core.Enums.ReservationSources.Booking &&
                            r.CheckInDate.Date <= date.Date &&
                            r.CheckOutDate.Date > date.Date);

                        if (manualBookingRes != null)
                        {
                            dayDto.ReservationId = manualBookingRes.Id;
                            dayDto.GuestName = manualBookingRes.GuestName;
                            dayDto.NightCount = (manualBookingRes.CheckOutDate.Date - manualBookingRes.CheckInDate.Date).Days;
                            dayDto.ReservationStatus = manualBookingRes.Status.ToString();
                            dayDto.Price = CalculateReservationNightlyPrice(manualBookingRes);
                        }
                    }
                }
                if (isAdmin) AddReservationDetails(dayDto, reservations);
                roomCalendar.Days.Add(dayDto);
                continue;
            }

            // Bu günü kapsayan rezervasyonları bul
            var checkInRes = reservations.FirstOrDefault(r =>
                r.CheckInDate.Date == date.Date);
            var checkOutRes = reservations.FirstOrDefault(r =>
                r.CheckOutDate.Date == date.Date);
            var stayRes = reservations.FirstOrDefault(r =>
                r.CheckInDate.Date < date.Date && r.CheckOutDate.Date > date.Date);

            if (checkInRes != null && checkOutRes != null && checkInRes.Id != checkOutRes.Id)
            {
                dayDto.Status = "checkin-checkout";
                occupiedCount++;
                if (isAdmin)
                {
                    dayDto.GuestName = $"↑ {GetShortName(checkOutRes.GuestName)} / ↓ {GetShortName(checkInRes.GuestName)}";
                    dayDto.FullGuestLabel = $"↑ {checkOutRes.GuestName} (çıkış) / ↓ {checkInRes.GuestName} (giriş)";
                    dayDto.ReservationId = checkInRes.Id;
                    dayDto.ReservationStatus = checkInRes.Status.ToString();
                    dayDto.NightCount = checkInRes.NightCount;
                    dayDto.Price = CalculateReservationNightlyPrice(checkInRes);
                }
            }
            else if (checkInRes != null)
            {
                dayDto.Status = "checkin";
                occupiedCount++;
                if (isAdmin)
                {
                    dayDto.GuestName = checkInRes.GuestName;
                    dayDto.ReservationId = checkInRes.Id;
                    dayDto.ReservationStatus = checkInRes.Status.ToString();
                    dayDto.NightCount = checkInRes.NightCount;
                    dayDto.Price = CalculateReservationNightlyPrice(checkInRes);
                    dayDto.ExternalUrl = ExtractUrl(checkInRes.Notes);
                }
            }
            else if (checkOutRes != null)
            {
                dayDto.Status = "checkout";
                if (isAdmin)
                {
                    dayDto.GuestName = checkOutRes.GuestName;
                    dayDto.ReservationId = checkOutRes.Id;
                    dayDto.ReservationStatus = checkOutRes.Status.ToString();
                    dayDto.NightCount = checkOutRes.NightCount;
                }
            }
            else if (stayRes != null)
            {
                dayDto.Status = "occupied";
                occupiedCount++;
                if (isAdmin)
                {
                    dayDto.GuestName = stayRes.GuestName;
                    dayDto.ReservationId = stayRes.Id;
                    dayDto.ReservationStatus = stayRes.Status.ToString();
                    dayDto.NightCount = stayRes.NightCount;
                    dayDto.Price = CalculateReservationNightlyPrice(stayRes);
                    dayDto.ExternalUrl = ExtractUrl(stayRes.Notes);
                }
            }
            else
            {
                dayDto.Status = "available";
            }

            if (isAdmin) AddReservationDetails(dayDto, reservations);
            roomCalendar.Days.Add(dayDto);
        }

        roomCalendar.OccupiedDays = occupiedCount;
        return roomCalendar;
    }

    private static decimal CalculateReservationNightlyPrice(Reservation reservation)
    {
        var nights = (reservation.CheckOutDate.Date - reservation.CheckInDate.Date).Days;
        if (nights <= 0)
            nights = reservation.NightCount > 0 ? reservation.NightCount : 1;

        return Math.Round(reservation.TotalPrice / nights, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Heritage: gün detayında kişi sayısı ve rezervasyon kaynağı (yalnız panel).</summary>
    private static void AddReservationDetails(CalendarDayDto day, IReadOnlyList<Reservation> reservations)
    {
        if (day.ReservationId is not { } id || reservations.FirstOrDefault(r => r.Id == id) is not { } reservation) return;
        day.GuestCount = reservation.GuestCount;
        day.Source = reservation.Source;
    }

    private static string GetShortName(string fullName)
    {
        var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 1) return fullName;
        return $"{parts[0]} {parts[^1][0]}.";
    }
    private static string? ExtractUrl(string? notes)
    {
        if (string.IsNullOrEmpty(notes)) return null;
        var match = System.Text.RegularExpressions.Regex.Match(notes, @"https?://\S+");
        return match.Success ? match.Value.TrimEnd('.', ',', ')', ']') : null;
    }

    public async Task<string> GenerateICalAsync(string roomCode)
    {
        var room = await _context.Rooms
            .FirstOrDefaultAsync(r => r.RoomCode == roomCode && r.IsActive);

        if (room == null)
        {
            var key = RoomCodeRules.AliasKey(roomCode);
            var owner = await _context.SiteSettings.Where(s => s.Key == key).Select(s => s.Value).SingleOrDefaultAsync();
            if (int.TryParse(owner, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var roomId))
                room = await _context.Rooms.FirstOrDefaultAsync(r => r.Id == roomId && r.IsActive);
        }
        if (room == null) return string.Empty;

        var now = DateTime.UtcNow;

        var reservations = await _context.Reservations
            .Where(r => r.RoomId == room.Id
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckOutDate >= now)
            .ToListAsync();

        var blockedDates = await _context.BlockedDates
            .Where(b => b.RoomId == room.Id
                     && b.EndDate >= now
                     && b.Source == "Manual")
            .ToListAsync();

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("BEGIN:VCALENDAR");
        sb.AppendLine("VERSION:2.0");
        sb.AppendLine("PRODID:-//Hotel Management//Hotel Management Calendar//TR");
        sb.AppendLine("CALSCALE:GREGORIAN");
        sb.AppendLine("METHOD:PUBLISH");
        sb.AppendLine($"X-WR-CALNAME:Hotel Management - {room.Name}");
        sb.AppendLine("X-WR-TIMEZONE:Europe/Istanbul");

        foreach (var res in reservations)
        {
            sb.AppendLine("BEGIN:VEVENT");
            sb.AppendLine($"UID:{res.Id}@example.com");
            sb.AppendLine($"DTSTAMP:{now:yyyyMMddTHHmmssZ}");
            sb.AppendLine($"DTSTART;VALUE=DATE:{res.CheckInDate:yyyyMMdd}");
            sb.AppendLine($"DTEND;VALUE=DATE:{res.CheckOutDate:yyyyMMdd}");
            sb.AppendLine($"SUMMARY:Rezervasyon - {res.GuestName}");
            sb.AppendLine("STATUS:CONFIRMED");
            sb.AppendLine("END:VEVENT");
        }

        foreach (var block in blockedDates)
        {
            sb.AppendLine("BEGIN:VEVENT");
            sb.AppendLine($"UID:{block.Id}-blocked@example.com");
            sb.AppendLine($"DTSTAMP:{now:yyyyMMddTHHmmssZ}");
            sb.AppendLine($"DTSTART;VALUE=DATE:{block.StartDate:yyyyMMdd}");
            sb.AppendLine($"DTEND;VALUE=DATE:{block.EndDate:yyyyMMdd}");
            sb.AppendLine("SUMMARY:Not available");
            sb.AppendLine("STATUS:CONFIRMED");
            sb.AppendLine("END:VEVENT");
        }

        sb.AppendLine("END:VCALENDAR");
        return sb.ToString();
    }

    public async Task<AvailabilityOverviewDto> GetAvailabilityOverviewAsync(int year, int month)
    {
        var cacheKey = $"availability_overview_{year}_{month}";

        if (_cache.TryGetValue(cacheKey, out AvailabilityOverviewDto? cached) && cached != null)
            return cached;

        var firstDay = new DateTime(year, month, 1);
        var lastDay = firstDay.AddMonths(1);
        var daysInMonth = (lastDay - firstDay).Days;

        // Tek sorguda tüm aktif oda ID'leri
        var roomIds = await _context.Rooms
            .Where(r => r.IsActive)
            .Select(r => r.Id)
            .ToListAsync();

        var totalRooms = roomIds.Count;
        if (totalRooms == 0)
            return new AvailabilityOverviewDto();

        // Tek sorguda tüm rezervasyonlar (sadece gerekli kolonlar)
        var reservations = await _context.Reservations
            .Where(r => roomIds.Contains(r.RoomId)
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckInDate < lastDay
                     && r.CheckOutDate > firstDay)
            .Select(r => new { r.RoomId, r.CheckInDate, r.CheckOutDate })
            .ToListAsync();

        // Tek sorguda tüm bloke günler
        var blockedDates = await _context.BlockedDates
            .Where(b => roomIds.Contains(b.RoomId)
                     && b.StartDate < lastDay
                     && b.EndDate > firstDay)
            .Select(b => new { b.RoomId, b.StartDate, b.EndDate })
            .ToListAsync();

        // Her gün için kaç oda dolu hesapla
        var fullyBlocked = new List<string>();

        for (int day = 1; day <= daysInMonth; day++)
        {
            var date = new DateTime(year, month, day);
            var nextDate = date.AddDays(1);

            // Bu günde dolu olan oda sayısı
            var occupiedRoomIds = new HashSet<int>();

            // Rezervasyonlardan dolu odalar (checkout günü sayılmaz)
            foreach (var r in reservations)
            {
                if (r.CheckInDate < nextDate && r.CheckOutDate > date)
                    occupiedRoomIds.Add(r.RoomId);
            }

            // Bloke günlerden dolu odalar
            foreach (var b in blockedDates)
            {
                if (b.StartDate < nextDate && b.EndDate > date)
                    occupiedRoomIds.Add(b.RoomId);
            }

            if (occupiedRoomIds.Count >= totalRooms)
                fullyBlocked.Add(date.ToString("yyyy-MM-dd"));
        }

        var result = new AvailabilityOverviewDto
        {
            FullyBlockedDates = fullyBlocked,
            TotalRooms = totalRooms
        };

        _cache.Set(cacheKey, result, TimeSpan.FromMinutes(5));

        return result;
    }

    // ===== MİSAFİR ODA × GÜN IZGARASI (Heritage rezervasyon sihirbazı) =====
    // Pencere en fazla MaxGridDays gece; doluluk ay başına iki sorguyla kurulup önbelleğe alınır
    // (anahtar GridCacheKey — rezervasyon, tarih kapatma ve kanal kaydında TenantAvailabilityCache ile temizlenir).
    // Fiyatlar pencere için tek sorgu. Rezervasyonun kimliği, misafiri, kaynağı hiçbir zaman bu modele girmez.
    public const int MaxGridDays = 31;

    public static string GridCacheKey(int year, int month) => $"public_availability_grid_{year}_{month}";

    public async Task<AvailabilityGridDto> GetPublicAvailabilityGridAsync(DateTime from, int days, string? langCode = null)
    {
        from = from.Date;
        days = Math.Clamp(days, 1, MaxGridDays);
        var to = from.AddDays(days); // dışlayıcı

        var rooms = await _context.Rooms
            .AsNoTracking()
            .Where(r => r.IsActive)
            .OrderBy(r => r.RoomCode)
            .Select(r => new { r.Id, r.Name, r.Capacity, r.BaseGuestCount, r.ExtraGuestPrice, r.BasePrice })
            .ToListAsync();

        var result = new AvailabilityGridDto { From = from, Days = days };
        if (rooms.Count == 0) return result;

        var names = new Dictionary<int, string>();
        if (!string.IsNullOrWhiteSpace(langCode) && langCode != "tr")
        {
            names = (await _context.RoomTranslations
                .AsNoTracking()
                .Where(t => t.Language.Code == langCode && t.Name != "")
                .Select(t => new { t.RoomId, t.Name })
                .ToListAsync())
                .GroupBy(t => t.RoomId)
                .ToDictionary(g => g.Key, g => g.First().Name);
        }

        // Aylık doluluk (önbellekli): oda → o ayın her gecesinin durumu.
        var months = new List<Dictionary<int, string[]>>();
        var monthStarts = new List<DateTime>();
        for (var m = new DateTime(from.Year, from.Month, 1); m < to; m = m.AddMonths(1))
        {
            monthStarts.Add(m);
            months.Add(await GetMonthOccupancyAsync(m.Year, m.Month));
        }

        var roomIds = rooms.Select(r => r.Id).ToList();
        var lastNight = to.AddDays(-1);
        var pricings = await _context.RoomPricings
            .AsNoTracking()
            .Where(p => roomIds.Contains(p.RoomId) && p.StartDate <= lastNight && p.EndDate >= from)
            .Select(p => new { p.RoomId, p.StartDate, p.EndDate, p.Price })
            .ToListAsync();

        foreach (var room in rooms)
        {
            var dto = new AvailabilityGridRoomDto
            {
                RoomId = room.Id,
                Name = names.GetValueOrDefault(room.Id) ?? room.Name,
                Capacity = room.Capacity,
                BaseGuestCount = room.BaseGuestCount,
                ExtraGuestPrice = room.ExtraGuestPrice
            };

            for (var date = from; date < to; date = date.AddDays(1))
            {
                var mi = monthStarts.FindIndex(ms => ms.Year == date.Year && ms.Month == date.Month);
                var status = months[mi].TryGetValue(room.Id, out var nights)
                    ? nights[date.Day - 1]
                    : AvailabilityNightStatus.Available;

                // RoomPricingService.GetPriceForDateAsync ile aynı kural: bitiş günü dahil sezon, yoksa taban.
                var season = pricings.FirstOrDefault(p => p.RoomId == room.Id && p.StartDate <= date && p.EndDate >= date);
                dto.Nights.Add(new AvailabilityGridNightDto
                {
                    Date = date,
                    Status = status,
                    BasePrice = season?.Price ?? room.BasePrice
                });
            }

            result.Rooms.Add(dto);
        }

        return result;
    }

    /// <summary>
    /// Ayın her gecesi için aktif odaların durumu. Kurallar müsaitlik kontrolüyle aynı (ReservationRepository.HasConflictAsync):
    /// iptal edilmemiş rezervasyon (giriş ≤ gece &lt; çıkış) = dolu; kapatılmış tarih ya da satışı durdurulan gece = kapalı.
    /// </summary>
    private async Task<Dictionary<int, string[]>> GetMonthOccupancyAsync(int year, int month)
    {
        var cacheKey = GridCacheKey(year, month);
        if (_cache.TryGetValue(cacheKey, out Dictionary<int, string[]>? cached) && cached != null)
            return cached;

        var firstDay = new DateTime(year, month, 1);
        var lastDay = firstDay.AddMonths(1);
        var daysInMonth = (lastDay - firstDay).Days;

        var roomIds = await _context.Rooms.Where(r => r.IsActive).Select(r => r.Id).ToListAsync();

        var reservations = await _context.Reservations
            .AsNoTracking()
            .Where(r => roomIds.Contains(r.RoomId)
                     && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                     && r.CheckInDate < lastDay
                     && r.CheckOutDate > firstDay)
            .Select(r => new { r.RoomId, r.CheckInDate, r.CheckOutDate })
            .ToListAsync();

        var blocked = await _context.BlockedDates
            .AsNoTracking()
            .Where(b => roomIds.Contains(b.RoomId)
                     && b.StartDate < lastDay
                     && b.EndDate > firstDay)
            .Select(b => new { b.RoomId, b.StartDate, b.EndDate })
            .ToListAsync();

        // Satışı durdurulan boş gece misafire kapalı görünür (kayıt da StayRules ile reddeder).
        var stopSell = (await _context.StayDayClosures
            .AsNoTracking()
            .Where(c => roomIds.Contains(c.RoomId) && c.StopSell && c.Date >= firstDay && c.Date < lastDay)
            .Select(c => new { c.RoomId, c.Date })
            .ToListAsync())
            .Select(c => (c.RoomId, c.Date.Date)).ToHashSet();

        var map = new Dictionary<int, string[]>();
        foreach (var roomId in roomIds)
        {
            var nights = new string[daysInMonth];
            for (var d = 0; d < daysInMonth; d++)
            {
                var night = firstDay.AddDays(d);
                var next = night.AddDays(1);
                nights[d] = blocked.Any(b => b.RoomId == roomId && b.StartDate < next && b.EndDate > night)
                    ? AvailabilityNightStatus.Closed
                    : reservations.Any(r => r.RoomId == roomId && r.CheckInDate < next && r.CheckOutDate > night)
                        ? AvailabilityNightStatus.Booked
                        : stopSell.Contains((roomId, night))
                            ? AvailabilityNightStatus.Closed
                            : AvailabilityNightStatus.Available;
            }
            map[roomId] = nights;
        }

        _cache.Set(cacheKey, map, TimeSpan.FromMinutes(5));
        return map;
    }
}
