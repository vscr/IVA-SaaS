using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Beklemedeki kartla ödemeli rezervasyonların ödeme durumu (alınamadı / bekleniyor / kontrol ediliyor), panel listeleri
/// ve misafir onay sayfası için toplu (Heritage CardPaymentStateLoader, 09.10.2026 satış 5b). Kural <see cref="GuestCardPaymentStates"/>.
/// Grupta ödeme kaydı istenen odaya yazılır; durum ve tahsilat grubun tüm odalarından okunur. Sorgular tenant filtresiyle.
/// </summary>
public static class CardPaymentStateLoader
{
    public static async Task<Dictionary<int, GuestCardPaymentState>> LoadAsync(ApplicationDbContext db, IEnumerable<Reservation> reservations)
    {
        var candidates = reservations
            .Where(r => r.PaymentMethod == PaymentMethods.CreditCard && r.Status == ReservationStatus.Pending)
            .ToList();
        if (candidates.Count == 0) return [];

        var groupKeys = candidates
            .Select(r => r.ExternalId)
            .Where(IsGroupKey)
            .Distinct()
            .ToList();
        var groupMembers = groupKeys.Count == 0
            ? []
            : await db.Reservations.AsNoTracking()
                .Where(r => groupKeys.Contains(r.ExternalId!))
                .Select(r => new { r.Id, r.ExternalId, r.PaidAmount })
                .ToListAsync();

        // Rezervasyon → (grup) üye kimlikleri ve toplam tahsilat.
        var members = candidates.ToDictionary(r => r.Id, r =>
        {
            if (!IsGroupKey(r.ExternalId)) return (Ids: new List<int> { r.Id }, Paid: r.PaidAmount);
            var group = groupMembers.Where(m => m.ExternalId == r.ExternalId).ToList();
            return (Ids: group.Select(m => m.Id).ToList(), Paid: group.Sum(m => m.PaidAmount));
        });

        var allIds = members.Values.SelectMany(m => m.Ids).Distinct().ToList();
        var payments = await db.Payments.AsNoTracking()
            .Where(p => allIds.Contains(p.ReservationId))
            .Select(p => new { p.ReservationId, p.Status, p.CreatedAt, p.Id })
            .ToListAsync();

        var result = new Dictionary<int, GuestCardPaymentState>();
        foreach (var r in candidates)
        {
            var (ids, paid) = members[r.Id];
            var statuses = payments
                .Where(p => ids.Contains(p.ReservationId))
                .OrderByDescending(p => p.CreatedAt).ThenByDescending(p => p.Id)
                .Select(p => p.Status)
                .ToList();
            var state = GuestCardPaymentStates.Resolve(r.PaymentMethod.ToString(), r.Status.ToString(), paid, statuses);
            if (state != GuestCardPaymentState.None)
                result[r.Id] = state;
        }
        return result;
    }

    private static bool IsGroupKey(string? externalId)
        => ReservationGroupKey.IsGroup(externalId);

    /// <summary>Panel rozeti: (css, ikon, metin, açıklama). None için null.</summary>
    public static (string Css, string Icon, string Text, string Title)? Badge(GuestCardPaymentState state) => state switch
    {
        GuestCardPaymentState.Failed => ("card-failed", "bi-x-octagon", "Kart ödemesi alınamadı",
            "Kart ödemesi oturumu başlatılamadı ya da reddedildi. Tahsilat yok; süre dolunca otomatik iptal edilir."),
        GuestCardPaymentState.Awaiting => ("card-awaiting", "bi-credit-card", "Kart ödemesi bekleniyor",
            "Misafir kartla ödemeyi seçti, ödeme henüz tamamlanmadı. Süre dolunca otomatik iptal edilir."),
        GuestCardPaymentState.Checking => ("card-checking", "bi-hourglass-split", "Ödeme kontrol ediliyor",
            "Kart tahsilatı rezervasyonla eşleştirilemedi ya da iadesi sonuçlanmadı; incelemede. Rezervasyon detayındaki ödeme geçmişine bakın."),
        _ => null
    };
}
