using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Theory]
    [InlineData("array", ChannexReadbackCellStatus.Matched, ChannexReadbackCellStatus.Matched)]
    [InlineData("map", ChannexReadbackCellStatus.Matched, ChannexReadbackCellStatus.Matched)]
    [InlineData("partial-array", ChannexReadbackCellStatus.Missing, ChannexReadbackCellStatus.Matched)]
    // Ana kişi (2) biliniyor: skaler yalnız ana kişi satırına atanır; diğer kişi gönderildi ama API'den okunamıyor.
    [InlineData("scalar", ChannexReadbackCellStatus.HiddenByApi, ChannexReadbackCellStatus.Matched)]
    // Planın ana seçeneği okunamadı: skaler hiçbir kişi satırına atanmaz (eski davranış).
    [InlineData("scalar", ChannexReadbackCellStatus.Unattributed, ChannexReadbackCellStatus.Unattributed, 0)]
    [InlineData("unreadable", ChannexReadbackCellStatus.Unreadable, ChannexReadbackCellStatus.Unreadable)]
    public async Task ReadbackDetailsIdentifyEachExpectedOccupancyWithoutAssigningAScalar(string shape,
        ChannexReadbackCellStatus first, ChannexReadbackCellStatus second, int primaryOccupancy = 2)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync(); type.ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        options.PropertyId = Guid.Parse(PropertyId).ToString("B");
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, shape, "100.00", primaryOccupancy: primaryOccupancy));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        var details = Assert.IsType<ChannexReadbackDetails>(result.Details);
        Assert.Equal(PropertyId, details.PropertyId);
        Assert.Equal(options.Environment, details.Environment);
        Assert.Equal(details.CheckedAt, (await db.ChannexSyncStates.SingleAsync()).LastReadbackAt);
        var prices = details.Cells.Where(c => c.Field == "Kişi fiyatı").OrderBy(c => c.Occupancy).ToList();
        Assert.Equal(2, prices.Count);
        Assert.Equal((1, first), (prices[0].Occupancy, prices[0].Status));
        Assert.Equal((2, second), (prices[1].Occupancy, prices[1].Status));
        Assert.All(prices, c =>
        {
            Assert.Equal((options.Today, RoomTypeId, NewRateId, type.Title), (c.Date, c.RoomTypeId, c.RatePlanId, c.RoomTypeTitle));
            Assert.Equal("100,00 TL", c.Expected);
            Assert.Equal(c.Status == ChannexReadbackCellStatus.Matched ? "100,00 TL" : null, c.Actual);
        });
        if (shape == "scalar" && primaryOccupancy == 0)
        {
            var scalar = Assert.Single(details.Cells, c => c.Field == "Tek fiyat (kişi eşleşmesi yok)");
            Assert.Null(scalar.Occupancy);
            Assert.Equal("100,00 TL", scalar.Actual);
            Assert.DoesNotContain(prices, c => c.Status == ChannexReadbackCellStatus.Matched);
            Assert.Equal(ChannexReadbackStatus.Partial, result.Status);
        }
        else if (shape == "scalar")
        {
            Assert.DoesNotContain(details.Cells, c => c.Field == "Tek fiyat (kişi eşleşmesi yok)");
            Assert.False(prices[0].NeedsAttention);
            Assert.Equal("Gönderildi, API'den okunamıyor", prices[0].StatusText);
            Assert.Equal(ChannexReadbackStatus.FullPrimary, result.Status);
            Assert.Equal(0, details.AttentionCells);
        }
        Assert.Equal(details.TotalCells, details.Cells.Count);
        Assert.Equal(details.Cells.Count(c => c.NeedsAttention), details.AttentionCells);
    }

    [Fact]
    public async Task DiagnosticPricePreservesExtraPrecisionThatCausedAMismatch()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.004"));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);
        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        var prices = result.Details!.Cells.Where(c => c.Field == "Kişi fiyatı").ToList();
        Assert.Equal(2, prices.Count);
        Assert.All(prices, c =>
        {
            Assert.Equal("100,00 TL", c.Expected);
            Assert.Equal("100,004 TL", c.Actual);
            Assert.Equal(ChannexReadbackCellStatus.Mismatch, c.Status);
        });
    }

    [Fact]
    public async Task MissingSampleDayIsReportedWithoutDowngradingAnotherDaysMatchingCells()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 2;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00"));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);
        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Equal(16, result.Details!.TotalCells);
        Assert.All(result.Details.Cells.Where(c => c.Date == options.Today), c => Assert.Equal(ChannexReadbackCellStatus.Matched, c.Status));
        Assert.All(result.Details.Cells.Where(c => c.Date == options.Today.AddDays(1)), c => Assert.Equal(ChannexReadbackCellStatus.Missing, c.Status));
        Assert.Equal(8, result.Details.MatchedCells);
        Assert.Equal(8, result.Details.AttentionCells);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("\"synthetic-secret-not-for-output\"")]
    public async Task InvalidStockHasSafeDiagnosticAndFailedVerdictInsteadOfThrowing(string stock)
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new DiagnosticResponseHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"),
            (uri, body) => { if (uri.AbsolutePath.EndsWith("/availability", StringComparison.Ordinal)) body["data"]![RoomTypeId]![options.Today.ToString("yyyy-MM-dd")] = JsonNode.Parse(stock); }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        var cell = Assert.Single(result.Details!.Cells, c => c.Field == "Stok");
        Assert.Equal(ChannexReadbackCellStatus.Unreadable, cell.Status);
        Assert.Null(cell.Actual);
        Assert.DoesNotContain("synthetic-secret", JsonSerializer.Serialize(result.Details));
    }

    [Fact]
    public async Task UnreadableRestrictionDoesNotHideAnotherRestrictionsMismatch()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new DiagnosticResponseHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"),
            (uri, body) =>
            {
                if (!uri.Query.Contains("min_stay_arrival", StringComparison.Ordinal)) return;
                var value = body["data"]![NewRateId]![options.Today.ToString("yyyy-MM-dd")]!;
                value["min_stay_arrival"] = "synthetic-secret-not-for-output";
                value["closed_to_arrival"] = true;
                value["debug"] = "synthetic-secret-not-for-output";
            }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Equal(ChannexReadbackCellStatus.Unreadable, Assert.Single(result.Details!.Cells, c => c.Field == "En az gece").Status);
        var arrival = Assert.Single(result.Details.Cells, c => c.Field == "Giriş kısıtı");
        Assert.Equal((ChannexReadbackCellStatus.Mismatch, "Açık", "Kapalı"), (arrival.Status, arrival.Expected, arrival.Actual));
        Assert.DoesNotContain("synthetic-secret", JsonSerializer.Serialize(result.Details));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRestrictionFieldsDistinguishExpectedDefaultsFromUnverifiedNondefaults(bool nondefault)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync(); type.ExternalRatePlanId = NewRateId;
        var options = Options(); options.HorizonDays = 1;
        if (nondefault) db.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = type.Id,
            StartDate = options.Today, EndDate = options.Today, MinStayArrival = 3, ClosedToArrival = true, ClosedToDeparture = true });
        await db.SaveChangesAsync();
        using var http = new HttpClient(new DiagnosticResponseHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"),
            (uri, body) => { if (uri.Query.Contains("min_stay_arrival", StringComparison.Ordinal)) body["data"]![NewRateId]![options.Today.ToString("yyyy-MM-dd")] = new JsonObject(); }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(nondefault ? ChannexReadbackStatus.Partial : ChannexReadbackStatus.Full, result.Status);
        var cells = result.Details!.Cells.Where(c => c.Field is "En az gece" or "Giriş kısıtı" or "Çıkış kısıtı").ToList();
        Assert.Equal(3, cells.Count);
        Assert.All(cells, c =>
        {
            Assert.Null(c.Actual);
            Assert.Equal(nondefault ? ChannexReadbackCellStatus.Missing : ChannexReadbackCellStatus.ExpectedDefault, c.Status);
        });
        // Satış durdurma ve en çok gece beklenen varsayılandadır; yanıtta olmamaları her iki durumda da varsayılan kabul edilir.
        Assert.All(result.Details.Cells.Where(c => c.Field is "Satış durdurma" or "En çok gece"), c => Assert.Equal(ChannexReadbackCellStatus.ExpectedDefault, c.Status));
        Assert.Equal(nondefault ? 2 : 5, result.Details.DefaultCells);
    }

    [Theory]
    [InlineData(true, 4, ChannexReadbackStatus.Full, ChannexReadbackCellStatus.Matched, ChannexReadbackCellStatus.Matched)]
    [InlineData(false, 4, ChannexReadbackStatus.Failed, ChannexReadbackCellStatus.Mismatch, ChannexReadbackCellStatus.Matched)]
    [InlineData(true, null, ChannexReadbackStatus.Failed, ChannexReadbackCellStatus.Matched, ChannexReadbackCellStatus.Mismatch)]
    [InlineData(true, 0, ChannexReadbackStatus.Failed, ChannexReadbackCellStatus.Matched, ChannexReadbackCellStatus.Mismatch)]
    public async Task StopSellAndMaxStayAreReadBackFromRoomRules(bool stopSellRead, int? maxStayRead, ChannexReadbackStatus verdict,
        ChannexReadbackCellStatus stopCell, ChannexReadbackCellStatus maxCell)
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var room = await db.Rooms.SingleAsync();
        var options = Options(); options.HorizonDays = 1;
        var today = options.Today.ToDateTime(TimeOnly.MinValue);
        db.StayDayClosures.Add(new StayDayClosure { RoomId = room.Id, Date = today, StopSell = true });
        db.StayRestrictions.Add(new StayRestriction { RoomId = room.Id, StartDate = today, EndDate = today, MinNights = 1, MaxNights = 4 });
        await db.SaveChangesAsync();
        var handler = new PerPersonReadbackHandler(options.Today, "array", "100.00", stopSellRead: stopSellRead, maxStayRead: maxStayRead);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(verdict, result.Status);
        var stop = Assert.Single(result.Details!.Cells, c => c.Field == "Satış durdurma");
        var max = Assert.Single(result.Details.Cells, c => c.Field == "En çok gece");
        Assert.Equal((stopCell, maxCell), (stop.Status, max.Status));
        Assert.Equal("4", max.Expected);
        Assert.Contains(handler.RestrictionQueries, q => q.Contains("stop_sell,max_stay", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NullMaxStayReadsBackAsNoLimit()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00", maxStayRead: null));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        Assert.Equal(ChannexReadbackCellStatus.Matched, Assert.Single(result.Details!.Cells, c => c.Field == "En çok gece").Status);
        Assert.Equal(ChannexReadbackCellStatus.Matched, Assert.Single(result.Details.Cells, c => c.Field == "Satış durdurma").Status);
    }

    [Fact]
    public async Task LargeReadbackKeepsTotalsAndPrioritizesUnverifiedCellsWithinDisplayLimit()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var property = await db.ChannelPropertyMappings.SingleAsync();
        // Boş tip yalnız stok taşır: tip başına bir stok hücresi (yanıtta yok → dikkat) ve bir "karşılaştırılmadı" hücresi.
        var emptyTypes = Enumerable.Range(1, 600).Select(i => new ChannelRoomType
        {
            ChannelPropertyMappingId = property.Id, Code = "empty-" + i, Title = "Empty " + i,
            ExternalRoomTypeId = Guid.NewGuid().ToString("D"), ExternalRatePlanId = Guid.NewGuid().ToString("D"), IsActive = true
        }).ToArray();
        db.ChannelRoomTypes.AddRange(emptyTypes);
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new DiagnosticResponseHandler(new PerPersonReadbackHandler(options.Today, "array", "100.00"),
            (uri, body) =>
            {
                if (uri.AbsolutePath.EndsWith("/availability", StringComparison.Ordinal))
                    body["data"]![emptyTypes[^1].ExternalRoomTypeId!] = new JsonObject { [options.Today.ToString("yyyy-MM-dd")] = 1 };
            }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        var details = result.Details!;
        Assert.Equal(1208, details.TotalCells);
        Assert.Equal(8, details.MatchedCells);
        Assert.Equal(600, details.AttentionCells);
        Assert.Equal(600, details.NotApplicableCells);
        Assert.Equal(ChannexReadbackDetails.MaxDisplayedCells, details.Cells.Count);
        Assert.Equal(708, details.OmittedCells);
        Assert.All(details.Cells, c => Assert.True(c.NeedsAttention));
        Assert.Equal((ChannexReadbackCellStatus.Mismatch, emptyTypes[^1].ExternalRoomTypeId), (details.Cells[0].Status, details.Cells[0].RoomTypeId));
    }

    [Fact]
    public async Task ManualDoctorRedirectShowsOnlyCurrentUsersMatchingReadbackWithoutAnotherApiCall()
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var options = Options(); options.HorizonDays = 1;
        var handler = new PerPersonReadbackHandler(options.Today, "scalar", "100.00");
        using var http = new HttpClient(handler);
        var client = new ChannexStagingClient(http);
        var sync = new ChannexSyncService(db, client, Microsoft.Extensions.Options.Options.Create(options));
        var tenant = await db.Tenants.SingleAsync(t => t.Id == db.CurrentTenantId);
        tenant.AllowedModulesJson = "[\"channel_channex\"]";
        tenant.ChannexWebhookEnabled = true; tenant.ChannexWebhookPropertyId = options.PropertyId;
        var store = new TenantIntegrationStore(db, new EphemeralDataProtectionProvider());
        await store.SaveChannexPlatformSettingsAsync(options);
        var connection = await sync.ConnectionAsync(default);
        var state = await sync.StateAsync(connection.Id, default);
        state.LastFeedPollAt = DateTime.UtcNow;
        foreach (var job in await db.ChannelSyncOutbox.ToListAsync()) job.Status = Core.Enums.ChannelSyncStatus.Completed;
        await db.SaveChangesAsync();
        var guard = new ChannexRuntimeGuard(db, store, new ConfigurationBuilder().Build(), SingleTenantCompatibility.CreateContext());
        var bookings = Service(db, http);
        var runtime = new ChannexRuntime(db, sync, bookings, client, guard);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var cache = new ChannexReadbackDetailsCache(new TenantMemoryCache(memory, SingleTenantCompatibility.CreateContext()));
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test")) };
        var controller = new ChannexController(db, sync, runtime, bookings, store, cache)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
            TempData = new TempDataDictionary(context, new ReadbackTempDataProvider())
        };

        Assert.IsType<RedirectToActionResult>(await controller.Doctor(default));
        Assert.Null(controller.TempData["ChannexError"]);
        var result = Assert.IsType<ViewResult>(await controller.Index(default));
        Assert.NotNull(Assert.IsType<ChannexOperationsViewModel>(result.Model).ReadbackDetails);
        Assert.Equal(2, handler.RestrictionQueries.Count);
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "another-user")], "test"));
        Assert.Null(Assert.IsType<ChannexOperationsViewModel>(Assert.IsType<ViewResult>(await controller.Index(default)).Model).ReadbackDetails);
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "owner")], "test"));
        state.LastReadbackAt = state.LastReadbackAt!.Value.AddMinutes(1); await db.SaveChangesAsync();
        Assert.Null(Assert.IsType<ChannexOperationsViewModel>(Assert.IsType<ViewResult>(await controller.Index(default)).Model).ReadbackDetails);
        Assert.Equal(2, handler.RestrictionQueries.Count);
    }

    private sealed class ReadbackTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class DiagnosticResponseHandler(HttpMessageHandler inner, Action<Uri, JsonObject> change) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!.AsObject();
            change(request.RequestUri!, body);
            response.Content.Dispose();
            response.Content = new StringContent(body.ToJsonString());
            return response;
        }
    }
}
