using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    // 22.11.2026 fiyat sadeleştirme: oda tipi fiyatı "tümüne uygula" kapalıyken de odalara yazılır; odaya yazılan fiyat mevcut
    // ARI değişiklik yakalamasını (ChannexChangeCapture) tetikler — yeni bir Channex çağrısı yoktur. Fiyat dışı bir değişiklik
    // (yatak düzeni) ARI bildirmez.
    [Fact]
    public async Task RoomTypePriceSaveWithoutApplyToAllQueuesTheExistingAriChange()
    {
        await using var db = await DatabaseAsync();
        var type = new RoomType { Name = "Standart", Capacity = 2, BaseGuestCount = 2, BasePrice = 100 };
        db.RoomTypes.Add(type);
        await db.SaveChangesAsync();
        var room = await db.Rooms.SingleAsync();
        room.RoomTypeId = type.Id; room.BaseGuestCount = 2;
        await db.SaveChangesAsync();
        db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new RoomTypeService(db, new RoomRepository(db));
        var edit = (await service.GetForEditAsync(type.Id))!;
        edit.BedLayout = "Çift kişilik";
        Assert.True((await service.SaveAsync(edit, false)).Success);
        db.ChangeTracker.Clear();
        Assert.Empty(await db.ChannelSyncOutbox.ToListAsync());

        edit = (await service.GetForEditAsync(type.Id))!;
        edit.BasePrice = 140;
        Assert.True((await service.SaveAsync(edit, false)).Success);
        db.ChangeTracker.Clear();
        Assert.Equal(140m, (await db.Rooms.SingleAsync()).BasePrice);
        var change = Assert.Single(await db.ChannelSyncOutbox.ToListAsync());
        Assert.Equal("ari_change", change.AggregateType);
        Assert.Equal(1, change.ChannelConnectionId);
    }
}
