using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace IVA.HotelManagement.Infrastructure.Data;

/// <summary>Durable ARI invalidation, saved atomically with the business write. No remote calls on the save path.</summary>
internal static class ChannexChangeCapture
{
    internal const string Aggregate = "ari_change";

    public static bool HasChanges(ApplicationDbContext db) => db.ChangeTracker.Entries().Any(AffectsAri);

    private static bool AffectsAri(EntityEntry entry)
    {
        if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) return false;
        // OTA'da satılan fiyat planı (ya da satıştan yeni çıkan): yüzde → fiyat, aktiflik/işaret/silme → stop_sell,
        // ad/pansiyon tipi → Channex içerik işi. OTA'da hiç satılmamış planın kaydı bildirim üretmez.
        if (entry.Entity is RatePlan plan)
        {
            var sold = entry.Property(nameof(RatePlan.SellOnChannels));
            var involved = entry.State == EntityState.Added ? plan.SellOnChannels
                : plan.SellOnChannels || sold.OriginalValue is true || sold.IsModified;
            return involved && (entry.State is EntityState.Added or EntityState.Deleted
                || new[] { nameof(RatePlan.SellOnChannels), nameof(RatePlan.IsActive), nameof(RatePlan.AdjustmentPercent),
                    nameof(RatePlan.BoardType), nameof(RatePlan.Name) }.Any(name => entry.Property(name).IsModified));
        }
        string[]? fields = entry.Entity switch
        {
            Reservation => ["RoomId", "CheckInDate", "CheckOutDate", "Status"],
            // PriceIncludesBreakfast: pansiyon tipi boş satılan planın meal_type değeri odanın kutusundan gelir.
            Room => ["BasePrice", "IsActive", "Capacity", "BaseGuestCount", "ExtraGuestPrice", "RoomTypeId", "PriceIncludesBreakfast"],
            RoomPricing => ["RoomId", "StartDate", "EndDate", "Price"],
            BlockedDate => ["RoomId", "StartDate", "EndDate"],
            StayRestriction => ["RoomId", "StartDate", "EndDate", "MinNights", "MaxNights"],
            StayDayClosure => ["RoomId", "Date", "ClosedToArrival", "ClosedToDeparture", "StopSell"],
            ChannelStayRestriction => ["ChannelRoomTypeId", "StartDate", "EndDate", "MinStayArrival", "ClosedToArrival", "ClosedToDeparture"],
            ChannelRoomType => ["IsActive", "ExternalRoomTypeId", "ExternalRatePlanId", "RoomTypeCreatePending", "RatePlanCreatePending"],
            ChannelRoomTypeMember => ["ChannelRoomTypeId", "RoomId", "IsActive"],
            ChannelRoomTypeRatePlan => ["ExternalRatePlanId", "CreatePending"],
            _ => null
        };
        // Update(detachedEntity) has no original snapshot: equal OriginalValue/CurrentValue does NOT
        // prove an unchanged database row. Treat explicitly modified ARI fields as an invalidation;
        // the delta planner suppresses any actual no-op before making a remote request.
        return fields != null && (entry.State is EntityState.Added or EntityState.Deleted
            || entry.State == EntityState.Modified && fields.Any(name => entry.Property(name).IsModified));
    }

    public static void Capture(ApplicationDbContext db, IEnumerable<int> connectionIds)
    {
        foreach (var id in connectionIds)
        {
            // Also reuse an uncommitted marker when SaveChanges is retried after a failure.
            if (db.ChangeTracker.Entries<ChannelSyncOutbox>().Any(e => e.State == EntityState.Added
                && e.Entity.ChannelConnectionId == id && e.Entity.AggregateType == Aggregate)) continue;
            db.ChannelSyncOutbox.Add(new ChannelSyncOutbox
            {
                TenantId = db.CurrentTenantId, ChannelConnectionId = id,
                Operation = ChannelSyncOperation.FullSync, AggregateType = Aggregate,
                IdempotencyKey = "ari-change:" + Guid.NewGuid().ToString("N"),
                PayloadJson = "{\"Version\":1,\"Kind\":\"ari_change\"}"
            });
        }
    }

    public static IQueryable<int> Connections(ApplicationDbContext db)
    {
        var property = db.Tenants.Where(t => t.Id == db.CurrentTenantId).Select(t => t.ChannexWebhookPropertyId);
        return db.ChannelConnections.AsNoTracking()
            .Where(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode)
            // A replaced property's historical queue must remain untouched. Before activation/mapping,
            // there may be no selected property; the first runtime pass still performs a full sync.
            .Where(c => property.All(id => id == null || id == "") || c.Properties.Any(p => property.Contains(p.ExternalPropertyId)))
            .Select(c => c.Id);
    }
}
