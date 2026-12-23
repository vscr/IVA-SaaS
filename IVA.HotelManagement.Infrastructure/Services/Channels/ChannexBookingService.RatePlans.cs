using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>
/// Gelen OTA rezervasyonunun fiyat planı (docs/RATE_PLAN_BOARD_TYPES.md §9.3). <c>rate_plan_id</c> (ya da
/// <c>meta.parent_rate_plan_id</c>) oda tipinin Standart planıysa Standart; satılan bir IVA planının eşlemesiyse o plan.
/// Plan misafir sitesindeki gibi rezervasyona dondurulur: ad, iade edilmezlik ve pansiyon tipi. Tanınmayan plan
/// rezervasyonu düşürmez: Standart olarak kaydedilir ve görünür uyarı açılır.
/// </summary>
public sealed partial class ChannexBookingService
{
    public const string UnmappedRatePlanIssue = "rate_plan_unmapped";

    /// <summary><paramref name="Plan"/> boş ve <paramref name="Known"/> doğru = Standart. Known yanlış = tanınmayan plan kimliği.</summary>
    private sealed record InboundRatePlan(RatePlan? Plan, bool Known, string? ExternalId);

    private async Task<InboundRatePlan> ResolveInboundRatePlanAsync(ChannelRoomType type, ChannexBookingRoom segment, bool requireId, CancellationToken ct)
    {
        var ids = new[] { segment.RatePlanId, segment.ParentRatePlanId }.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).ToList();
        if (ids.Count == 0) return new(null, !requireId, null);
        if (ids.Any(id => Same(type.ExternalRatePlanId, id))) return new(null, true, type.ExternalRatePlanId);
        var mappings = await db.ChannelRoomTypeRatePlans.AsNoTracking()
            .Where(m => m.ChannelRoomTypeId == type.Id && m.ExternalRatePlanId != null).ToListAsync(ct);
        var mapping = mappings.FirstOrDefault(m => ids.Any(id => Same(m.ExternalRatePlanId, id)));
        if (mapping == null) return new(null, false, ids[0]);
        // Eşleme var ama IVA planı silinmiş: plan bilgisi dondurulamaz, Standart + uyarı.
        var plan = await db.RatePlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == mapping.RatePlanId, ct);
        return new(plan, plan != null, mapping.ExternalRatePlanId);
    }

    private static bool Same(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    /// <summary>Misafir sitesindeki dondurma (ReservationService): plan adı, iade edilmezlik (koşul adı = plan adı) ve etkin
    /// pansiyon tipi. Standart OTA rezervasyonunda bugünkü gibi pansiyon tipi boş kalır (OTA kahvaltıyı ayrı satmış olabilir).</summary>
    private static void FreezeRatePlan(Reservation reservation, RatePlan? plan, bool roomIncludesBreakfast)
    {
        var previousName = reservation.RatePlanName;
        reservation.RatePlanName = plan?.Name;
        reservation.NonRefundable = plan?.NonRefundable == true;
        reservation.BoardType = plan == null ? null : BoardTypes.Effective(plan.BoardType, roomIncludesBreakfast);
        if (plan?.NonRefundable == true) reservation.CancellationPolicyName = plan.Name;
        else if (previousName != null && reservation.CancellationPolicyName == previousName) reservation.CancellationPolicyName = null;
    }

    // Uyarı rezervasyonla aynı SaveChanges'te yazılır (ara kayıt yok); aynı rezervasyon için açık uyarı tekrarlanmaz.
    private async Task UnmappedRatePlanIssueAsync(int connectionId, ChannexBookingData data, string? externalId, CancellationToken ct)
    {
        var reference = Cut(data.BookingId, 200);
        if (db.ChannelSyncIssues.Local.Any(i => i.ChannelConnectionId == connectionId && i.IssueType == UnmappedRatePlanIssue && i.ExternalReference == reference && !i.IsResolved)
            || await db.ChannelSyncIssues.AnyAsync(i => i.ChannelConnectionId == connectionId && i.IssueType == UnmappedRatePlanIssue
                && i.ExternalReference == reference && !i.IsResolved, ct))
            return;
        db.ChannelSyncIssues.Add(new ChannelSyncIssue { ChannelConnectionId = connectionId, IssueType = UnmappedRatePlanIssue,
            ExternalReference = reference, Severity = ChannelSyncIssueSeverity.Error,
            Message = Cut($"OTA rezervasyonu IVA'da eşlemesi olmayan bir Channex fiyat planıyla geldi ({externalId ?? "-"}); Standart fiyat planıyla kaydedildi. " +
                "Rezervasyonun koşullarını (iade, pansiyon) ve Channex/OTA plan eşlemesini kontrol edin.", 2000) });
    }
}
