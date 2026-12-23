using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Gerçek Channex, per_person (OBP) planı GET restrictions?filter[restrictions]=rate ile günde tek skaler `rate` olarak okur:
// planın ana (is_primary) kişi sayısının fiyatı. Skaler yalnız o fiyatla karşılaştırılır.
public sealed partial class ChannexIntegrationTests
{
    // Oda: 2 kişilik, standart 1 kişi, ek kişi 40 → 1 kişi 100, 2 kişi 140. Channex planının ana seçeneği 1 kişi.
    private static async Task<(ApplicationDbContext Db, ChannexOptions Options)> PrimaryReadbackDatabaseAsync(
        bool occupancyPricing = true)
    {
        var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        if (occupancyPricing)
        {
            var room = await db.Rooms.SingleAsync();
            room.BaseGuestCount = 1; room.ExtraGuestPrice = 40;
        }
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        return (db, options);
    }

    [Fact]
    public async Task PerPersonScalarEqualToPrimaryPriceIsFullPrimaryAndVerified()
    {
        var (db, options) = await PrimaryReadbackDatabaseAsync();
        await using var _ = db;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "scalar", "100.00", primaryOccupancy: 1));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);

        var result = await service.VerifyDetailedAsync(connection, default);

        Assert.Equal(ChannexReadbackStatus.FullPrimary, result.Status);
        Assert.Equal("full_primary", result.StatusKey);
        Assert.Contains("Channex okumada yalnız ana kişi sayısının fiyatını gösteriyor; diğer kişi fiyatları gönderildi ama API'den okunamıyor.",
            result.Summary);
        Assert.Empty(result.Errors);
        var state = await db.ChannexSyncStates.SingleAsync();
        Assert.Equal("full_primary", state.LastReadbackStatus);
        Assert.True("full_primary".Length <= 20);
        Assert.Equal(result.Summary, state.LastReadbackError);
        Assert.Null(await service.VerifyAsync(connection, default));
        Assert.True(new ChannexOperationsViewModel { State = state }.VerifyDone);

        var prices = result.Details!.Cells.Where(c => c.Field == "Kişi fiyatı").OrderBy(c => c.Occupancy).ToList();
        Assert.Equal((1, ChannexReadbackCellStatus.Matched, "100,00 TL", "100,00 TL"),
            (prices[0].Occupancy!.Value, prices[0].Status, prices[0].Expected, prices[0].Actual));
        Assert.Equal((2, ChannexReadbackCellStatus.HiddenByApi, "140,00 TL", (string?)null),
            (prices[1].Occupancy!.Value, prices[1].Status, prices[1].Expected, prices[1].Actual));
        Assert.Equal(0, result.Details.AttentionCells);
    }

    [Fact]
    public async Task PerPersonScalarEqualToNonPrimaryOccupancyPriceFails()
    {
        var (db, options) = await PrimaryReadbackDatabaseAsync();
        await using var _ = db;
        // 140 = 2 kişinin fiyatı (IVA'nın gönderdiği bir kişi fiyatı), ama planın ana kişisi 1: uyuşmazlık.
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "scalar", "140.00", primaryOccupancy: 1));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);

        var result = await service.VerifyDetailedAsync(connection, default);

        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Contains("fiyat uyuşmuyor", result.Summary);
        var state = await db.ChannexSyncStates.SingleAsync();
        Assert.Equal("failed", state.LastReadbackStatus);
        Assert.False(new ChannexOperationsViewModel { State = state }.VerifyDone);
        Assert.Equal(ChannexReadbackCellStatus.Mismatch,
            Assert.Single(result.Details!.Cells, c => c.Field == "Kişi fiyatı" && c.Occupancy == 1).Status);
    }

    [Fact]
    public async Task PerPersonFullRatesArrayStaysFullWithPrimaryKnown()
    {
        var (db, options) = await PrimaryReadbackDatabaseAsync(occupancyPricing: false);
        await using var _ = db;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00", primaryOccupancy: 1));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        Assert.Null(result.Summary);
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
    }

    [Fact]
    public async Task PerRoomScalarMatchIsFull()
    {
        var (db, options) = await PrimaryReadbackDatabaseAsync(occupancyPricing: false);
        await using var _ = db;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "scalar", "100.00", "per_room"));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.Equal(ChannexReadbackCellStatus.Matched, Assert.Single(result.Details!.Cells, c => c.Field == "Fiyat").Status);
    }

    [Fact]
    public async Task PartialRestrictionReadbackKeepsPartialEvenWhenScalarMatchesPrimary()
    {
        var (db, options) = await PrimaryReadbackDatabaseAsync();
        await using var _ = db;
        var type = await db.ChannelRoomTypes.SingleAsync();
        db.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = type.Id,
            StartDate = options.Today, EndDate = options.Today, MinStayArrival = 3 });
        await db.SaveChangesAsync();
        // Kısıt okumasında en az gece alanı yok (beklenen 3, varsayılan değil): kısıt doğrulaması kısmi.
        using var http = new HttpClient(new DiagnosticResponseHandler(
            new PerPersonReadbackHandler(options.Today, "scalar", "100.00", primaryOccupancy: 1),
            (uri, body) =>
            {
                if (uri.Query.Contains("min_stay_arrival", StringComparison.Ordinal))
                    body["data"]![NewRateId]![options.Today.ToString("yyyy-MM-dd")]!.AsObject().Remove("min_stay_arrival");
            }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Partial, result.Status);
        Assert.Contains("Kısıt doğrulaması kısmi", result.Summary);
        Assert.Contains("Ana kişi fiyatı doğrulandı", result.Summary);
        var state = await db.ChannexSyncStates.SingleAsync();
        Assert.Equal("partial", state.LastReadbackStatus);
        Assert.False(new ChannexOperationsViewModel { State = state }.VerifyDone);
    }

    [Theory]
    [InlineData("full", true, "Tam doğrulandı", "ok", false)]
    [InlineData("full_primary", true, "Tam doğrulandı (ana kişi fiyatı)", "ok", true)]
    [InlineData("partial", false, "Kısmi doğrulandı", "warn", false)]
    [InlineData("failed", false, "Doğrulama başarısız", "danger", false)]
    public void OwnerStatusTreatsPrimaryOnlyReadbackAsVerified(string status, bool verified, string badge, string tone, bool note)
    {
        var model = new ChannexOperationsViewModel
        {
            Configured = true, PlatformActive = true,
            State = new ChannexSyncState { LastReadbackStatus = status, LastReadbackAt = DateTime.UtcNow, LastFeedPollAt = DateTime.UtcNow }
        };

        Assert.Equal(verified, model.VerifyDone);
        Assert.Equal(verified ? "success" : "warning", model.OwnerTone);
        Assert.Equal((badge, tone), model.ReadbackBadge!.Value);
        Assert.Equal(note, model.ReadbackBadgeNote?.Contains("API'den okunamıyor", StringComparison.Ordinal) == true);
        Assert.Null(new ChannexOperationsViewModel().ReadbackBadge);
    }
}
