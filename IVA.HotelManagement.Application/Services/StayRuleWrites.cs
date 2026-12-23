using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Kalış kuralı yazımları (en az/en çok gece, giriş/çıkış kapalı gün, satış durdurma). Transaction açmaz: <see cref="StayRuleService"/>
/// kendi transaction'ında, Fiyatlandırma toplu formu (<see cref="RoomCalendarBulkService"/>) diğer satırlarla aynı transaction'da
/// çağırır. Oda kimlikleri çağıran tarafta doğrulanmış olmalı; sorgular tenant filtresinden geçer.
/// Her işlem yalnız KENDİ alanını değiştirir: en az gece en çok geceyi, giriş/çıkış satış durdurmayı korur (ve tersi).
/// </summary>
internal static class StayRuleWrites
{
    /// <summary>
    /// Seçilen günlerde en az gece kuralını uygular (o günlerin en çok gece kuralı korunur); 0/1/boş yalnız kaldırır.
    /// (Eklenen, kaldırılan/değişen) kural sayısını döner.
    /// </summary>
    public static Task<(int Set, int Released)> SetMinStayAsync(ApplicationDbContext db, int roomId, DateTime from, DateTime to, int? minNights)
    {
        var nights = minNights is int value and > 1 ? value : 1;
        return RewriteNightsAsync(db, roomId, from, to, nights > 1, current => (nights, current.Max));
    }

    /// <summary>
    /// Seçilen günlerde en çok gece kuralını uygular (o günlerin en az gece kuralı korunur); 0/boş yalnız kaldırır.
    /// (Eklenen, kaldırılan/değişen) kural sayısını döner.
    /// </summary>
    public static Task<(int Set, int Released)> SetMaxStayAsync(ApplicationDbContext db, int roomId, DateTime from, DateTime to, int? maxNights)
    {
        int? nights = maxNights is int value and > 0 ? value : null;
        return RewriteNightsAsync(db, roomId, from, to, nights != null, current => (current.Min, nights));
    }

    /// <summary>Bir en az / en çok gece değişikliği (yazılmadan önce denetlenir). <see cref="IsMin"/> hangi alanın değiştiğini söyler;
    /// <see cref="Nights"/> boş/0/1 (en az) ya da boş/0 (en çok) kaldırma demektir.</summary>
    public sealed record NightsChange(int RoomId, DateTime From, DateTime To, bool IsMin, int? Nights);

    /// <summary>
    /// Değişiklikler sırayla uygulandığında bir girişte en az gece en çok geceden büyük kalıyorsa panel iletisi, kalmıyorsa null.
    /// Hiçbir şey yazmaz: kayıtlı kurallar okunur, değişiklikler bellekte gün gün uygulanır (toplu formda aynı kayıttaki en az ve en
    /// çok gece satırları birlikte değerlendirilir).
    /// </summary>
    public static async Task<string?> NightsConflictAsync(ApplicationDbContext db, IReadOnlyList<NightsChange> changes)
    {
        foreach (var room in changes.GroupBy(c => c.RoomId))
        {
            var first = room.Min(c => c.From.Date);
            var last = room.Max(c => c.To.Date);
            var rules = await db.StayRestrictions.AsNoTracking()
                .Where(r => r.RoomId == room.Key && r.StartDate <= last && r.EndDate >= first).ToListAsync();
            var days = new Dictionary<DateTime, (int Min, int? Max)>();
            foreach (var change in room)
                for (var day = change.From.Date; day <= change.To.Date; day = day.AddDays(1))
                {
                    if (!days.TryGetValue(day, out var value))
                    {
                        var rule = rules.FirstOrDefault(r => r.StartDate.Date <= day && r.EndDate.Date >= day);
                        value = rule == null ? (1, null) : (Math.Max(1, rule.MinNights), rule.MaxNights);
                    }
                    days[day] = change.IsMin
                        ? (change.Nights is int min and > 1 ? min : 1, value.Max)
                        : (value.Min, change.Nights is int max and > 0 ? max : null);
                }
            var conflict = days.Where(d => d.Value.Max is int max && d.Value.Min > max).OrderBy(d => d.Key).ToList();
            if (conflict.Count == 0) continue;
            var code = await db.Rooms.AsNoTracking().Where(r => r.Id == room.Key).Select(r => r.RoomCode).FirstOrDefaultAsync();
            var (date, nights) = (conflict[0].Key, conflict[0].Value);
            return $"Oda {code} için {date:dd.MM.yyyy} girişinde en az gece ({nights.Min}) en çok geceden ({nights.Max}) büyük olamaz. " +
                "Önce diğer kuralı değiştirin.";
        }
        return null;
    }

    /// <summary>
    /// Gün başına giriş/çıkış kapanışı: seçilen günlerde yeni durum eskisinin yerini alır (satış durdurma korunur); üç alan da
    /// boş kalırsa satır silinir. (Eklenen/değişen, kaldırılan) gün sayısını döner.
    /// </summary>
    public static Task<(int Set, int Removed)> SetDayClosuresAsync(ApplicationDbContext db, int roomId, IReadOnlyList<DateTime> days,
        bool closedToArrival, bool closedToDeparture) =>
        SetDayFlagsAsync(db, roomId, days,
            c => c.ClosedToArrival == closedToArrival && c.ClosedToDeparture == closedToDeparture,
            c => { c.ClosedToArrival = closedToArrival; c.ClosedToDeparture = closedToDeparture; },
            closedToArrival || closedToDeparture);

    /// <summary>
    /// Gün başına satış durdurma: seçilen gecelerde açılır ya da kapanır (giriş/çıkış kapanışı korunur); üç alan da boş kalırsa satır
    /// silinir. (Eklenen/değişen, kaldırılan) gün sayısını döner.
    /// </summary>
    public static Task<(int Set, int Removed)> SetStopSellAsync(ApplicationDbContext db, int roomId, IReadOnlyList<DateTime> days, bool stopSell) =>
        SetDayFlagsAsync(db, roomId, days, c => c.StopSell == stopSell, c => c.StopSell = stopSell, stopSell);

    private static async Task<(int Set, int Removed)> SetDayFlagsAsync(ApplicationDbContext db, int roomId, IReadOnlyList<DateTime> days,
        Func<StayDayClosure, bool> unchanged, Action<StayDayClosure> apply, bool setting)
    {
        if (days.Count == 0) return (0, 0);
        var (firstDay, lastDay) = (days[0], days[^1]);
        var existing = await db.StayDayClosures
            .Where(c => c.RoomId == roomId && c.Date >= firstDay && c.Date <= lastDay)
            .ToDictionaryAsync(c => c.Date.Date);
        int set = 0, removed = 0;
        foreach (var day in days)
        {
            existing.TryGetValue(day, out var current);
            if (current == null)
            {
                if (!setting) continue;
                var added = new StayDayClosure { RoomId = roomId, Date = day };
                apply(added);
                db.StayDayClosures.Add(added);
                set++;
                continue;
            }
            if (unchanged(current)) continue;
            apply(current);
            if (!current.ClosedToArrival && !current.ClosedToDeparture && !current.StopSell)
            {
                db.StayDayClosures.Remove(current);
                removed++;
            }
            else if (setting) set++;
            else removed++;
        }
        await db.SaveChangesAsync();
        return (set, removed);
    }

    /// <summary>
    /// [from, to] girişlerinin kalış süresi kuralını gün gün yeniden yazar: kayıtlı kuralların bu günleri dışında kalan kısmı korunur
    /// (kesme/bölme), içerideki günler <paramref name="apply"/> ile değişir, aynı değerli ardışık günler tek satır olur; kuralsız
    /// (en az 1, en çok yok) günlere satır açılmaz. (Ayar uygulandıysa açılan satır sayısı, kesilen/silinen eski satır sayısı) döner.
    /// </summary>
    private static async Task<(int Set, int Released)> RewriteNightsAsync(ApplicationDbContext db, int roomId, DateTime from, DateTime to,
        bool setting, Func<(int Min, int? Max), (int Min, int? Max)> apply)
    {
        from = from.Date;
        to = to.Date;
        var overlapping = await db.StayRestrictions
            .Where(r => r.RoomId == roomId && r.StartDate <= to && r.EndDate >= from)
            .ToListAsync();
        var days = new List<(DateTime Day, int Min, int? Max)>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var rule = overlapping.FirstOrDefault(r => r.StartDate.Date <= day && r.EndDate.Date >= day);
            var (min, max) = apply(rule == null ? (1, null) : (Math.Max(1, rule.MinNights), rule.MaxNights));
            days.Add((day, min, max));
        }

        ClipOutside(db, overlapping, roomId, from, to);
        var inserted = 0;
        var i = 0;
        while (i < days.Count)
        {
            var j = i;
            while (j + 1 < days.Count && days[j + 1].Min == days[i].Min && days[j + 1].Max == days[i].Max) j++;
            if (days[i].Min > 1 || days[i].Max != null)
            {
                db.StayRestrictions.Add(new StayRestriction
                {
                    RoomId = roomId, StartDate = days[i].Day, EndDate = days[j].Day, MinNights = days[i].Min, MaxNights = days[i].Max
                });
                inserted++;
            }
            i = j + 1;
        }
        if (overlapping.Count > 0 || inserted > 0) await db.SaveChangesAsync();
        return (setting ? inserted : 0, overlapping.Count);
    }

    /// <summary>
    /// Kayıtlı kalış süresi kurallarından [start, end] günlerini çıkarır: tamamen kapsanan silinir, bir ucu taşan kısaltılır,
    /// iki ucu taşan ikiye bölünür (en az ve en çok gece korunur).
    /// </summary>
    private static void ClipOutside(ApplicationDbContext db, IEnumerable<StayRestriction> overlapping, int roomId, DateTime start, DateTime end)
    {
        foreach (var r in overlapping)
        {
            var keepBefore = r.StartDate.Date < start;
            var keepAfter = r.EndDate.Date > end;
            if (keepBefore && keepAfter)
            {
                db.StayRestrictions.Add(new StayRestriction
                {
                    RoomId = roomId, StartDate = end.AddDays(1), EndDate = r.EndDate, MinNights = r.MinNights, MaxNights = r.MaxNights
                });
                r.EndDate = start.AddDays(-1);
            }
            else if (keepBefore) r.EndDate = start.AddDays(-1);
            else if (keepAfter) r.StartDate = end.AddDays(1);
            else db.StayRestrictions.Remove(r);
        }
    }

    /// <summary>[start, end] günleri (bitiş dahil); <paramref name="weekdays"/> doluysa yalnız o haftanın günleri.</summary>
    public static IEnumerable<DateTime> DaysOf(DateTime start, DateTime end, IReadOnlyCollection<DayOfWeek> weekdays)
    {
        for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
            if (weekdays.Count == 0 || weekdays.Contains(day.DayOfWeek)) yield return day;
    }
}
