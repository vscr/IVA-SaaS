using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    private const string ThirdRoomTypeId = "88888888-8888-4888-8888-888888888888";
    private const string ThirdPlanId = "99999999-9999-4999-8999-999999999999";

    [Fact]
    public async Task EmptyRoomTypeDoesNotDowngradeCompletePriceReadback()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var property = await db.ChannelPropertyMappings.SingleAsync();
        property.RoomTypes.Add(new ChannelRoomType
        {
            Code = "empty", Title = "Empty room type", ExternalRoomTypeId = ThirdRoomTypeId,
            ExternalRatePlanId = ThirdPlanId, RatePlanDisplayName = "IVA EMPTY"
        });
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00",
            secondRoomTypeId: ThirdRoomTypeId, secondPlanId: ThirdPlanId));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http),
            Microsoft.Extensions.Options.Options.Create(options));

        var verdict = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);
        Assert.Equal(ChannexReadbackStatus.Full, verdict.Status);
        Assert.Null(verdict.Summary);
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
    }

    [Fact]
    public async Task ScalarAndWithheldPricesProduceBothPartialReasons()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var secondRoom = new Room
        {
            Id = 2, Name = "Room 102", RoomCode = "102", Capacity = 2,
            BaseGuestCount = 1, BasePrice = 100, ExtraGuestPrice = 40
        };
        db.Rooms.Add(secondRoom);
        var property = await db.ChannelPropertyMappings.SingleAsync();
        property.RoomTypes.Add(new ChannelRoomType
        {
            Code = "withheld", Title = "Withheld room type", ExternalRoomTypeId = ThirdRoomTypeId,
            ExternalRatePlanId = ThirdPlanId, RatePlanDisplayName = "IVA WITHHELD",
            Members = [new ChannelRoomTypeMember { Room = secondRoom, IsActive = true }]
        });
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "scalar", "100.00",
            secondRoomTypeId: ThirdRoomTypeId, secondPlanId: ThirdPlanId, secondRoomCount: 1));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http),
            Microsoft.Extensions.Options.Options.Create(options));

        var verdict = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);
        // Skaler planın ana kişi fiyatına eşit (ana kişi doğrulaması), ama bekletilen fiyat gerçek kısmi neden: durum Kısmi kalır.
        Assert.Equal(ChannexReadbackStatus.Partial, verdict.Status);
        Assert.Contains("Ana kişi fiyatı doğrulandı", verdict.Summary);
        Assert.DoesNotContain("Kısmi doğrulama", verdict.Summary);
        Assert.Contains("Fiyat doğrulanmadı", verdict.Summary);
        Assert.Contains(verdict.Details!.Cells, c => c.RatePlanId == ThirdPlanId && c.Status == ChannexReadbackCellStatus.Withheld);
        Assert.Equal("partial", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
    }
}
