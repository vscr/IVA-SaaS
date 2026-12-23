using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage "eski misafir" tespiti ve kara liste rozeti (Faz 6.8b) tek yerde: rezervasyon listesi, detay ve Bugün ekranı aynı
/// kuralı kullanır. Anahtar <see cref="GuestKey"/> (telefon son 10 hane, yoksa e-posta). Acente rezervasyonları kapsam dışı
/// (rozet almaz, geçmişte sayılmaz); iptal konaklama sayılmaz. Eski misafir: bu rezervasyonun giriş gününden KESİN önce farklı
/// bir giriş günü var (aynı gün açılan çok odalı grup kendini etiketlemez). Otel ayrımı DbContext filtresiyle gelir.
/// </summary>
public static class GuestBadges
{
    public static async Task<Dictionary<int, GuestBadge>> LoadAsync(ApplicationDbContext db, IEnumerable<int> reservationIds)
    {
        var ids = reservationIds.Distinct().ToList();
        var result = new Dictionary<int, GuestBadge>();
        if (ids.Count == 0) return result;

        var targets = await db.Reservations.AsNoTracking()
            .Where(r => ids.Contains(r.Id) && r.AgencyId == null && r.Source != ReservationSources.Agency)
            .Select(r => new { r.Id, r.GuestPhone, r.GuestEmail, r.CheckInDate })
            .ToListAsync();
        var keyed = targets
            .Select(r => (r.Id, Key: GuestKey.Of(r.GuestPhone, r.GuestEmail), CheckIn: r.CheckInDate.Date))
            .Where(r => r.Key != null)
            .ToList();
        if (keyed.Count == 0) return result;

        var history = new Dictionary<string, HashSet<DateTime>>(StringComparer.Ordinal);
        foreach (var h in await db.Reservations.AsNoTracking()
                     .Where(r => r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                         && r.AgencyId == null && r.Source != ReservationSources.Agency)
                     .Select(r => new { r.GuestPhone, r.GuestEmail, r.CheckInDate })
                     .ToListAsync())
        {
            var key = GuestKey.Of(h.GuestPhone, h.GuestEmail);
            if (key == null) continue;
            if (!history.TryGetValue(key, out var dates)) history[key] = dates = [];
            dates.Add(h.CheckInDate.Date);
        }

        var blacklisted = (await db.GuestProfiles.AsNoTracking().Where(p => p.IsBlacklisted).Select(p => p.Key).ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (id, key, checkIn) in keyed)
        {
            var prior = history.TryGetValue(key!, out var dates) ? dates.Count(d => d < checkIn) : 0;
            var isBlacklisted = blacklisted.Contains(key!);
            if (prior > 0 || isBlacklisted)
                result[id] = new GuestBadge(prior > 0, prior, isBlacklisted);
        }
        return result;
    }
}
