using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public static class ChannexMappingRules
{
    public static ChannexTestRatePlan Validate(ChannexInventory inventory, Room? localRoom, string? roomTypeId, string? ratePlanId)
    {
        if (localRoom == null || !localRoom.IsActive)
            throw new ChannexStagingException("Aktif bir IVA odası seçin.");
        var room = inventory.RoomTypes.SingleOrDefault(r => r.Id == roomTypeId && r.PropertyId == inventory.Property.Id)
            ?? throw new ChannexStagingException("Seçilen oda tipi bu test oteline ait değil. Envanteri yenileyin.");
        if (room.CountOfRooms != 1 || room.RoomKind != "room")
            throw new ChannexStagingException("Bu testte her IVA odası, oda adedi 1 ve türü room olan ayrı bir Channex oda tipine eşleştirilir.");
        if (room.Adults > localRoom.Capacity)
            throw new ChannexStagingException("Channex yetişkin kapasitesi IVA odasının toplam kapasitesini aşamaz.");
        return inventory.RatePlans.SingleOrDefault(r => r.Id == ratePlanId && r.RoomTypeId == room.Id && r.PropertyId == inventory.Property.Id)
            ?? throw new ChannexStagingException("Seçilen fiyat planı bu Channex oda tipine ait değil.");
    }
}
