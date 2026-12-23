using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Karar 9 (docs/RATE_PLAN_BOARD_TYPES.md): Standart rate plan'a meal_type yalnız operatör isteğiyle ve bağlı OTA kanalı
// yokken yazılır; yeni plan oluşturma ayar kapalıyken meal_type göndermez.
public sealed partial class ChannexIntegrationTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task StandardMealTypeIsWrittenOnlyWithoutConnectedChannels(int channels, bool succeeds)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new LegacyMigrationHandler { Channels = 0 };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        await service.MigrateLegacyRatePlanAsync(type.ChannelPropertyMappingId, type.Id, default);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
        // Ayar kapalı (varsayılan): yeni plan oluşturulurken meal_type gitmedi.
        Assert.False(handler.Replacement!.Value.TryGetProperty("meal_type", out _));
        var putsBefore = handler.Puts;

        handler.Channels = channels;
        if (succeeds)
        {
            var message = await service.SetStandardMealTypeAsync(type.ChannelPropertyMappingId, type.Id, default);
            Assert.Contains("geri okumayla doğrulandı", message);
            Assert.Equal("room_only", handler.Replacement!.Value.GetProperty("meal_type").GetString());
            Assert.Equal(putsBefore + 1, handler.Puts);
            // İkinci çağrı aynı değeri yeniden göndermez.
            Assert.Contains("zaten", await service.SetStandardMealTypeAsync(type.ChannelPropertyMappingId, type.Id, default));
            Assert.Equal(putsBefore + 1, handler.Puts);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SetStandardMealTypeAsync(type.ChannelPropertyMappingId, type.Id, default));
            Assert.Contains("bağlı OTA", error.Message);
            Assert.Equal(putsBefore, handler.Puts);
            Assert.False(handler.Replacement!.Value.TryGetProperty("meal_type", out _));
        }
    }

    [Fact]
    public async Task NewStandardPlanCarriesMealTypeOnlyWhenEnabled()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room).SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        foreach (var member in type.Members) member.Room.PriceIncludesBreakfast = true;
        await db.SaveChangesAsync();
        var handler = new LegacyMigrationHandler();
        using var http = new HttpClient(handler);
        var options = Options();
        options.SendMealType = true;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.MigrateLegacyRatePlanAsync(type.ChannelPropertyMappingId, type.Id, default);
        Assert.Equal("bed_and_breakfast", handler.Replacement!.Value.GetProperty("meal_type").GetString());
    }
}
