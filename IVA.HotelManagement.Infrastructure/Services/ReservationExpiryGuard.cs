using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Beklemedeki rezervasyonun süre aşımıyla iptal edilmemesi gereken durumlar (Heritage ReservationExpiryGuard, 09.10.2026
/// satış 5b). Ödeme alınmış (tahsilat defterinde satır → <c>PaidAmount</c> &gt; 0) ya da kart ödemesi sonuçlanmamışsa
/// (incelemede ya da son 30 dakikada açılmış ödeme oturumu) rezervasyon kendiliğinden iptal edilmez; önceden iptal edilip
/// tahsilat "inceleme"ye düşüyordu.
/// </summary>
public static class ReservationExpiryGuard
{
    private static readonly string[] HeldStatuses = { "Success", "ReviewRequired", "Refunding", "RefundUnknown" };

    // Açık ödeme sayfası: sağlayıcı oturumu 30 dk geçerli, sonra terk edilmiş sayılır.
    public static readonly TimeSpan OpenSessionLifetime = Core.Helpers.CardPaymentSession.Lifetime;

    public static async Task<bool> IsProtectedAsync(ApplicationDbContext db, Reservation reservation, DateTime utcNow, CancellationToken ct = default)
    {
        if (reservation.PaidAmount > 0)
            return true;

        var ids = new List<int> { reservation.Id };
        if (!string.IsNullOrEmpty(reservation.ExternalId) && reservation.ExternalId.StartsWith(ReservationGroupKey.Prefix, StringComparison.Ordinal))
        {
            if (await db.Reservations.AnyAsync(r => r.ExternalId == reservation.ExternalId && r.PaidAmount > 0, ct))
                return true;
            ids = await db.Reservations.Where(r => r.ExternalId == reservation.ExternalId).Select(r => r.Id).ToListAsync(ct);
        }

        var openSince = utcNow - OpenSessionLifetime;
        return await db.Payments.AnyAsync(p => ids.Contains(p.ReservationId)
            && (HeldStatuses.Contains(p.Status) || (p.Status == "Pending" && p.CreatedAt >= openSince)), ct);
    }
}
