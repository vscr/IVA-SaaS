using System.Data;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed class ChannexStagingMappingService(ApplicationDbContext db)
{
    public const string ProviderCode = "channex-staging";

    public Task<List<Room>> GetRoomsAsync(CancellationToken ct) =>
        db.Rooms.AsNoTracking().Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToListAsync(ct);

    public Task<List<ChannelRoomMapping>> GetMappingsAsync(CancellationToken ct) =>
        db.ChannelRoomMappings.AsNoTracking()
            .Include(m => m.Room).Include(m => m.RatePlanMappings)
            .Include(m => m.ChannelPropertyMapping)
            .Where(m => m.ChannelPropertyMapping.ChannelConnection.ProviderCode == ProviderCode)
            .OrderBy(m => m.Room.RoomCode).ToListAsync(ct);

    public async Task SaveAsync(ChannexInventory inventory, int roomId, string? roomTypeId, string? ratePlanId, CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(ct);
        // Serializable plus unique indexes protect against competing mapping requests.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var localRoom = await db.Rooms.SingleOrDefaultAsync(r => r.Id == roomId, ct);
        var rate = ChannexMappingRules.Validate(inventory, localRoom, roomTypeId, ratePlanId);
        var displayName = "Channex Staging " + inventory.Property.Id;
        var connection = await db.ChannelConnections.Include(c => c.Properties).ThenInclude(p => p.RoomMappings)
            .ThenInclude(m => m.RatePlanMappings)
            .SingleOrDefaultAsync(c => c.ProviderCode == ProviderCode && c.DisplayName == displayName, ct);
        if (connection == null)
        {
            connection = new ChannelConnection
            {
                ProviderCode = ProviderCode, DisplayName = displayName, ApiBaseUrl = ChannexStagingClient.BaseUrl,
                IsEnabled = false // Mapping only; no background synchronization or stored API key.
            };
            db.ChannelConnections.Add(connection);
        }
        var property = connection.Properties.SingleOrDefault(p => p.LocalPropertyKey == "default");
        if (property == null)
        {
            property = new ChannelPropertyMapping { ExternalPropertyId = inventory.Property.Id };
            connection.Properties.Add(property);
        }
        if (property.ExternalPropertyId != inventory.Property.Id)
            throw new ChannexStagingException("Kayıtlı bağlantının otel kimliği uyuşmuyor.");
        property.PropertyName = Truncate(inventory.Property.Title, 200);
        if (property.RoomMappings.Any(m => m.ExternalRoomTypeId == roomTypeId && m.RoomId != roomId))
            throw new ChannexStagingException("Bu Channex oda tipi başka bir IVA odasına eşleştirilmiş. Önce mevcut eşleştirmeyi kaldırın.");
        var mapping = property.RoomMappings.SingleOrDefault(m => m.RoomId == roomId);
        if (mapping != null && mapping.ExternalRoomTypeId != roomTypeId)
            throw new ChannexStagingException("Bu IVA odasının başka bir oda tipi eşleştirmesi var. Önce mevcut eşleştirmeyi kaldırın.");
        if (mapping == null)
        {
            mapping = new ChannelRoomMapping { RoomId = roomId, ExternalRoomTypeId = roomTypeId! };
            property.RoomMappings.Add(mapping);
        }
        var plan = mapping.RatePlanMappings.SingleOrDefault(r => r.LocalRatePlanCode == "STANDARD");
        if (plan == null)
        {
            plan = new ChannelRatePlanMapping { LocalRatePlanCode = "STANDARD" };
            mapping.RatePlanMappings.Add(plan);
        }
        plan.ExternalRatePlanId = rate.Id;
        plan.DisplayName = Truncate(rate.Title, 200);
        plan.IsActive = true;
        mapping.IsActive = true;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task RemoveAsync(int id, CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(ct);
        var mapping = await db.ChannelRoomMappings
            .Include(m => m.ChannelPropertyMapping)
            .SingleOrDefaultAsync(m => m.Id == id && m.ChannelPropertyMapping.ChannelConnection.ProviderCode == ProviderCode, ct)
            ?? throw new ChannexStagingException("Channex test eşleştirmesi bulunamadı.");
        if (await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == mapping.ChannelPropertyMapping.ChannelConnectionId && j.Status != Core.Enums.ChannelSyncStatus.Completed, ct))
            throw new ChannexStagingException("Gönderim kuyruğu boşalmadan eşleştirme kaldırılamaz.");
        db.ChannelRoomMappings.Remove(mapping);
        await db.SaveChangesAsync(ct);
    }

    private static string Truncate(string value, int limit) => value.Length <= limit ? value : value[..limit];
}
