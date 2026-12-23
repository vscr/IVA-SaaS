using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Heritage: en az/en çok gece kuralları, giriş/çıkış kapalı günler ve satışı durdurulan geceler (oda başına, tenant kapsamlı
/// — sorgu filtresi). Hesap <see cref="StayRules"/>. Yazım <see cref="StayRuleWrites"/> (yeni kural eskisinin günlerinde yalnız kendi
/// alanını değiştirir); Fiyatlandırma sayfasında toplu formdan <see cref="RoomCalendarBulkService"/> aynı yardımcılarla yazar,
/// buradaki metotlar tek tek çağrılar içindir. Channex'e ayrı gönderim yok: kanal planlayıcısı her turda bu tabloları okur.
/// Satış durdurma müsaitlik takvimlerinde kapalı göründüğü için onu değiştiren yazımlar müsaitlik önbelleğini temizler.</summary>
public class StayRuleService : IStayRuleService
{
    public const int MaxRangeDays = 366;

    private readonly ApplicationDbContext _context;
    private readonly TenantAvailabilityCache? _availability;

    public StayRuleService(ApplicationDbContext context, TenantAvailabilityCache? availability = null)
    {
        _context = context;
        _availability = availability;
    }

    public async Task<int> MinNightsAsync(int roomId, DateTime checkIn) =>
        (await CheckAsync(roomId, checkIn, checkIn.AddDays(1))).MinNights;

    public async Task<StayRuleCheck> CheckAsync(int roomId, DateTime checkIn, DateTime checkOut) =>
        (await CheckAsync(new[] { roomId }, checkIn, checkOut))[roomId];

    public async Task<IReadOnlyDictionary<int, StayRuleCheck>> CheckAsync(IReadOnlyCollection<int> roomIds, DateTime checkIn, DateTime checkOut)
    {
        var arrival = checkIn.Date;
        var departure = checkOut.Date;
        var rules = await _context.StayRestrictions.AsNoTracking()
            .Where(r => roomIds.Contains(r.RoomId) && r.StartDate <= arrival && r.EndDate >= arrival)
            .ToListAsync();
        // Giriş ve çıkış günü kapanışları + konaklamanın satışı durdurulan geceleri (giriş dahil, çıkış hariç).
        var closures = await _context.StayDayClosures.AsNoTracking()
            .Where(c => roomIds.Contains(c.RoomId)
                && (c.Date == arrival || c.Date == departure || (c.StopSell && c.Date >= arrival && c.Date < departure)))
            .ToListAsync();
        return roomIds.Distinct().ToDictionary(id => id, id => StayRules.Check(rules, closures, id, arrival, departure));
    }

    public async Task<string?> PanelWarningAsync(int roomId, DateTime checkIn, DateTime checkOut)
    {
        if (roomId <= 0 || checkOut <= checkIn) return null;
        var check = await CheckAsync(roomId, checkIn, checkOut);
        if (check.Ok) return null;
        var name = await _context.Rooms.AsNoTracking().Where(r => r.Id == roomId).Select(r => r.Name).FirstOrDefaultAsync();
        return StayRules.PanelWarning(name ?? "Oda", check);
    }

    public async Task<(bool Success, string? Error, int Changed)> SetMinStayAsync(
        IReadOnlyCollection<int> roomIds, DateTime start, DateTime end, int? minNights)
    {
        var error = await ValidateAsync(roomIds, start, end, "en az gece kuralı konamaz");
        if (error != null) return (false, error, 0);
        if (minNights is < 0 or > StayRules.MaxMinNights)
            return (false, $"En az gece 2 ile {StayRules.MaxMinNights} arasında olmalı (kuralı kaldırmak için boş bırakın).", 0);

        // Yeni kural seçilen günlerde eskisinin yerini alır (en çok gece korunur); 0/1/boş yalnız kaldırır. Geçmiş günlere dokunulmaz.
        return await SetNightsAsync(roomIds, start, end, isMin: true, minNights,
            (roomId, from, to) => StayRuleWrites.SetMinStayAsync(_context, roomId, from, to, minNights));
    }

    public async Task<(bool Success, string? Error, int Changed)> SetMaxStayAsync(
        IReadOnlyCollection<int> roomIds, DateTime start, DateTime end, int? maxNights)
    {
        var error = await ValidateAsync(roomIds, start, end, "en çok gece kuralı konamaz");
        if (error != null) return (false, error, 0);
        if (maxNights is < 0 or > StayRules.MaxMaxNights)
            return (false, $"En çok gece 1 ile {StayRules.MaxMaxNights} arasında olmalı (kuralı kaldırmak için boş bırakın).", 0);

        // Yeni kural seçilen günlerde eskisinin yerini alır (en az gece korunur); 0/boş yalnız kaldırır.
        return await SetNightsAsync(roomIds, start, end, isMin: false, maxNights,
            (roomId, from, to) => StayRuleWrites.SetMaxStayAsync(_context, roomId, from, to, maxNights));
    }

    private async Task<(bool Success, string? Error, int Changed)> SetNightsAsync(IReadOnlyCollection<int> roomIds, DateTime start,
        DateTime end, bool isMin, int? nights, Func<int, DateTime, DateTime, Task<(int Set, int Released)>> write)
    {
        var today = DateTime.Today;
        var from = start.Date < today ? today : start.Date;
        var to = end.Date;
        var ids = roomIds.Distinct().ToList();
        // En az gece en çok geceden büyük kalacaksa hiçbir şey yazılmaz.
        if (await StayRuleWrites.NightsConflictAsync(_context,
                ids.Select(id => new StayRuleWrites.NightsChange(id, from, to, isMin, nights)).ToList()) is { } conflict)
            return (false, conflict, 0);
        var setting = isMin ? nights is > 1 : nights is > 0;
        var changed = 0;
        await using var transaction = await _context.Database.BeginTransactionAsync();
        foreach (var roomId in ids)
        {
            var (set, released) = await write(roomId, from, to);
            changed += setting ? set : released;
        }
        await transaction.CommitAsync();
        return (true, null, changed);
    }

    public async Task<(bool Success, string? Error, int Changed)> SetDayClosuresAsync(IReadOnlyCollection<int> roomIds,
        DateTime start, DateTime end, bool closedToArrival, bool closedToDeparture, IReadOnlyCollection<DayOfWeek> weekdays) =>
        await SetDaysAsync(roomIds, start, end, weekdays, "giriş/çıkış durumu değiştirilemez", invalidates: false,
            (roomId, days) => StayRuleWrites.SetDayClosuresAsync(_context, roomId, days, closedToArrival, closedToDeparture));

    public async Task<(bool Success, string? Error, int Changed)> SetStopSellAsync(IReadOnlyCollection<int> roomIds,
        DateTime start, DateTime end, bool stopSell, IReadOnlyCollection<DayOfWeek> weekdays) =>
        await SetDaysAsync(roomIds, start, end, weekdays, "satış durumu değiştirilemez", invalidates: true,
            (roomId, days) => StayRuleWrites.SetStopSellAsync(_context, roomId, days, stopSell));

    private async Task<(bool Success, string? Error, int Changed)> SetDaysAsync(IReadOnlyCollection<int> roomIds, DateTime start,
        DateTime end, IReadOnlyCollection<DayOfWeek> weekdays, string pastVerb, bool invalidates,
        Func<int, IReadOnlyList<DateTime>, Task<(int Set, int Removed)>> write)
    {
        var today = DateTime.Today;
        var error = await ValidateAsync(roomIds, start, end, pastVerb);
        if (error != null) return (false, error, 0);
        var days = StayRuleWrites.DaysOf(start.Date < today ? today : start.Date, end.Date, weekdays).ToList();
        if (days.Count == 0) return (false, "Seçilen aralıkta seçilen haftanın günlerinden hiçbiri yok.", 0);

        // Gün başına satır: seçilen günlerde yeni durum eskisinin yerini alır; üç alan da boş kalırsa satır silinir.
        var changed = 0;
        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            foreach (var roomId in roomIds.Distinct())
            {
                var (set, removed) = await write(roomId, days);
                changed += set + removed;
            }
            await transaction.CommitAsync();
        }
        if (invalidates)
            foreach (var roomId in roomIds.Distinct())
                _availability?.Invalidate(roomId, days[0], days[^1].AddDays(1));
        return (true, null, changed);
    }

    public async Task<List<StayRestrictionListDto>> ListUpcomingAsync()
    {
        var today = DateTime.Today;
        return await _context.StayRestrictions.AsNoTracking()
            .Where(r => r.EndDate >= today)
            .OrderBy(r => r.Room.RoomCode).ThenBy(r => r.StartDate)
            .Select(r => new StayRestrictionListDto(r.Id, r.RoomId, r.Room.RoomCode, r.Room.Name, r.StartDate, r.EndDate,
                r.MinNights, r.MaxNights))
            .ToListAsync();
    }

    public async Task<int> DeleteManyAsync(IReadOnlyCollection<int> ids)
    {
        var rows = await _context.StayRestrictions.Where(r => ids.Contains(r.Id)).ToListAsync();
        _context.StayRestrictions.RemoveRange(rows);
        await _context.SaveChangesAsync();
        return rows.Count;
    }

    public async Task<List<StayDayClosureListDto>> ListUpcomingClosuresAsync()
    {
        var today = DateTime.Today;
        var days = await _context.StayDayClosures.AsNoTracking()
            .Where(c => c.Date >= today)
            .OrderBy(c => c.Room.RoomCode).ThenBy(c => c.Date)
            .Select(c => new { c.Id, c.RoomId, c.Room.RoomCode, c.Room.Name, c.Date, c.ClosedToArrival, c.ClosedToDeparture, c.StopSell })
            .ToListAsync();

        // Aynı oda + aynı tür, aralarında en fazla bir hafta boşluk → tek satır (haftanın günüyle girilen kural tek satır).
        var list = new List<StayDayClosureListDto>();
        foreach (var room in days.GroupBy(d => d.RoomId))
        {
            var run = new List<(int Id, DateTime Date)>();
            var first = room.First();
            (bool Arrival, bool Departure, bool StopSell) current = (first.ClosedToArrival, first.ClosedToDeparture, first.StopSell);
            void Flush()
            {
                if (run.Count == 0) return;
                var start = run[0].Date;
                var end = run[^1].Date;
                var contiguous = (end - start).Days + 1 == run.Count;
                list.Add(new StayDayClosureListDto(run.Select(r => r.Id).ToList(), first.RoomId, first.RoomCode, first.Name,
                    start, end, run.Count, current.Arrival, current.Departure,
                    contiguous ? [] : run.Select(r => r.Date.DayOfWeek).Distinct().OrderBy(d => ((int)d + 6) % 7).ToList(),
                    current.StopSell));
                run.Clear();
            }
            foreach (var day in room.OrderBy(d => d.Date))
            {
                var kind = (day.ClosedToArrival, day.ClosedToDeparture, day.StopSell);
                if (run.Count > 0 && (kind != current || (day.Date - run[^1].Date).Days > 7)) Flush();
                current = kind;
                run.Add((day.Id, day.Date));
            }
            Flush();
        }
        return list;
    }

    public async Task<int> DeleteClosuresAsync(IReadOnlyCollection<int> ids)
    {
        var rows = await _context.StayDayClosures.Where(c => ids.Contains(c.Id)).ToListAsync();
        _context.StayDayClosures.RemoveRange(rows);
        await _context.SaveChangesAsync();
        foreach (var row in rows.Where(r => r.StopSell))
            _availability?.Invalidate(row.RoomId, row.Date, row.Date.AddDays(1));
        return rows.Count;
    }

    // Oda kimlikleri tenant filtresinden geçer: başka otelin ya da pasif oda seçilemez.
    private async Task<string?> ValidateAsync(IReadOnlyCollection<int> roomIds, DateTime start, DateTime end, string pastVerb)
    {
        if (roomIds.Count == 0) return "En az bir oda seçin.";
        var ids = roomIds.Distinct().ToList();
        var found = await _context.Rooms.AsNoTracking().CountAsync(r => ids.Contains(r.Id) && r.IsActive);
        if (found != ids.Count) return "Seçilen oda bulunamadı.";
        if (start == default || end == default) return "Başlangıç ve bitiş tarihini seçin.";
        if (end.Date < start.Date) return "Bitiş tarihi başlangıçtan önce olamaz.";
        if ((end.Date - start.Date).TotalDays >= MaxRangeDays) return $"Aralık en fazla {MaxRangeDays} gün olabilir.";
        if (end.Date < DateTime.Today) return $"Geçmiş tarihlere {pastVerb}.";
        return null;
    }
}
