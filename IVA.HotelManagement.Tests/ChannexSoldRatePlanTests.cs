using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// OTA'da satılan IVA fiyat planları (docs/RATE_PLAN_BOARD_TYPES.md §9). Korunan kurallar:
//   • "Kanal yöneticisinde (OTA) sat" işaretli plan her eşlenmiş oda tipinde bir kez oluşturulur (kişi başı, manuel, TRY, meal_type);
//     yanıt kaybolursa baseline + imzayla sahiplenilir, ikinci POST yok; başlık çakışmasında hiç POST yok.
//   • Fiyat Standart'ın kişi fiyatlarından misafir sitesinin yüzde/yuvarlamasıyla; kısıtlar Standart'la aynı; stok oda tipi başına bir kez.
//   • İşaret kalkınca plan silinmez: bütün takvimde stop_sell; yeniden işaretlenince o plan tam gönderilir.
//   • Gelen rezervasyon planı dondurulur; tanınmayan plan Standart + görünür uyarı (rezervasyon düşmez).
public sealed partial class ChannexIntegrationTests
{
    private const string SoldTitle = "101 - Room 101 — Kahvaltı Dahil";

    private static async Task<RatePlan> SoldPlanAsync(ApplicationDbContext db, string name = "Kahvaltı Dahil", decimal percent = 7.5m,
        BoardType? board = BoardType.BedAndBreakfast, bool sell = true)
    {
        var plan = new RatePlan { Name = name, AdjustmentPercent = percent, BoardType = board, IsActive = true, SellOnChannels = sell };
        db.RatePlans.Add(plan);
        await db.SaveChangesAsync();
        return plan;
    }

    private static async Task<(ChannexSyncService Service, ChannelConnection Connection, ChannexOptions Options)> SoldServiceAsync(
        ApplicationDbContext db, HttpMessageHandler handler, int horizon = 5)
    {
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        (await db.Rooms.SingleAsync()).BasePrice = 95m;
        await db.SaveChangesAsync();
        var options = Options();
        options.HorizonDays = horizon;
        var service = new ChannexSyncService(db, new ChannexStagingClient(new HttpClient(handler)), Microsoft.Extensions.Options.Options.Create(options));
        return (service, await service.ConnectionAsync(default), options);
    }

    [Fact]
    public async Task SoldPlanIsCreatedOncePerRoomTypeAndALostResponseIsAdoptedWithoutASecondPost()
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db);
        await SoldPlanAsync(db, "Esnek", 5m, null, sell: false);
        var handler = new SoldPlanChannexHandler { LoseNextCreate = true };
        var (service, connection, _) = await SoldServiceAsync(db, handler);

        var result = await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default);

        Assert.Empty(result.Errors);
        var create = Assert.Single(handler.Creates);
        Assert.Equal((SoldTitle, "per_person", "manual", "TRY", "bed_and_breakfast", RoomTypeId),
            ((string)create["title"]!, (string)create["sell_mode"]!, (string)create["rate_mode"]!, (string)create["currency"]!,
                (string)create["meal_type"]!, (string)create["room_type_id"]!));
        // Standart'la aynı kişi seçenekleri: 1..Kapasite, tek birincil (BaseGuestCount).
        Assert.Equal(new[] { (1, false), (2, true) }, create["options"]!.AsArray()
            .Select(o => ((int)o!["occupancy"]!, (bool)o["is_primary"]!)).ToArray());
        var mapping = await db.ChannelRoomTypeRatePlans.SingleAsync();
        Assert.Equal((plan.Id, handler.LastCreatedId, false, SoldTitle, "bed_and_breakfast"),
            (mapping.RatePlanId, mapping.ExternalRatePlanId, mapping.CreatePending, mapping.Title, mapping.MealType));
        Assert.Null(mapping.CreateBaselineJson);

        // Worker turu: veritabanında iş yok → Channex'e hiç gidilmez. Operatör senkronu: yeniden POST yok.
        var requests = handler.Requests;
        Assert.Empty((await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default)).Errors);
        Assert.Equal(requests, handler.Requests);
        Assert.Empty((await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default)).Errors);
        Assert.Single(handler.Creates);
        Assert.Empty(handler.Puts);
        Assert.Empty(await db.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync());
    }

    [Fact]
    public async Task UnreadableCreateStaysPendingAndTheNextWorkerTurnAdoptsItWithoutPostingAgain()
    {
        await using var db = await DatabaseAsync();
        await SoldPlanAsync(db);
        var handler = new SoldPlanChannexHandler { LoseNextCreate = true, FailReadsAfterLostCreate = true };
        var (service, connection, _) = await SoldServiceAsync(db, handler);

        var result = await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default);
        Assert.Contains(result.Errors, e => e.Contains("belirsiz", StringComparison.Ordinal));
        var mapping = await db.ChannelRoomTypeRatePlans.SingleAsync();
        Assert.True(mapping.CreatePending);
        Assert.NotNull(mapping.CreateBaselineJson);
        Assert.NotNull(mapping.CreateSignature);
        Assert.Equal(ChannexSyncService.RatePlanMappingIssue, (await db.ChannelSyncIssues.SingleAsync(i => !i.IsResolved)).IssueType);

        // Açık uyarıya rağmen bekleyen oluşturma her turda kanıtla uzlaştırılır (POST göndermez).
        handler.FailReads = false;
        Assert.Empty((await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default)).Errors);
        Assert.Single(handler.Creates);
        Assert.Equal((handler.LastCreatedId, false), (mapping.ExternalRatePlanId, mapping.CreatePending));
        Assert.Empty(await db.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync());
    }

    [Fact]
    public async Task TitleCollisionNeverPostsAndTheWorkerDoesNotRetryUntilTheOperatorSyncs()
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db);
        var handler = new SoldPlanChannexHandler();
        handler.AddPlan("99999999-0000-4000-8000-000000000001", RoomTypeId, SoldTitle, "per_room", null);
        var (service, connection, _) = await SoldServiceAsync(db, handler);

        var result = await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default);
        Assert.Contains(result.Errors, e => e.Contains("zaten var", StringComparison.Ordinal));
        Assert.Empty(handler.Creates);
        var issue = await db.ChannelSyncIssues.SingleAsync(i => !i.IsResolved);
        Assert.Equal((ChannexSyncService.RatePlanMappingIssue, $"{(await db.ChannelRoomTypes.SingleAsync()).Id}:{plan.Id}"),
            (issue.IssueType, issue.ExternalReference));

        var requests = handler.Requests;
        await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);
        Assert.Equal(requests, handler.Requests);

        // IVA plan adı değişti, operatör içeriği senkronize etti: yeni başlıkla bir kez oluşturulur, uyarı kapanır.
        (await db.RatePlans.SingleAsync(p => p.Id == plan.Id)).Name = "Oda Kahvaltı";
        await db.SaveChangesAsync();
        Assert.Empty((await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default)).Errors);
        Assert.Equal("101 - Room 101 — Oda Kahvaltı", (string)Assert.Single(handler.Creates)["title"]!);
        Assert.Empty(await db.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NameAndBoardChangesAreWrittenOnlyWithoutConnectedChannels(int channels)
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db);
        var handler = new SoldPlanChannexHandler { Channels = channels };
        var (service, connection, _) = await SoldServiceAsync(db, handler);
        await service.ReconcileSoldRatePlansAsync(connection, automatic: false, default);
        var remoteId = handler.LastCreatedId!;

        var stored = await db.RatePlans.SingleAsync(p => p.Id == plan.Id);
        stored.Name = "Yarım Pansiyon";
        stored.BoardType = BoardType.HalfBoard;
        await db.SaveChangesAsync();
        var result = await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);

        Assert.Single(handler.Creates);
        if (channels == 0)
        {
            Assert.Empty(result.Errors.Concat(result.Notes));
            var put = Assert.Single(handler.Puts);
            Assert.Equal((remoteId, "101 - Room 101 — Yarım Pansiyon", "half_board"),
                (put.Id, (string)put.Body["title"]!, (string)put.Body["meal_type"]!));
            Assert.Equal("half_board", (await db.ChannelRoomTypeRatePlans.SingleAsync()).MealType);
            Assert.Empty(await db.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync());
        }
        else
        {
            // Bağlı OTA kanalı varken içerik yazılmaz (fail-closed); uyarı açılır, fiyat/kısıt gönderimi sürer.
            Assert.Empty(handler.Puts);
            Assert.Contains(result.Notes, n => n.Contains("bağlı OTA kanalı", StringComparison.Ordinal));
            var issue = await db.ChannelSyncIssues.SingleAsync(i => !i.IsResolved);
            Assert.Equal((ChannexSyncService.RatePlanMappingIssue, ChannelSyncIssueSeverity.Warning), (issue.IssueType, issue.Severity));
            Assert.Equal(SoldTitle, (await db.ChannelRoomTypeRatePlans.SingleAsync()).Title);
        }
    }

    [Fact]
    public async Task SoldPlanAriFollowsTheWebsiteFormulaCopiesRestrictionsAndClosesAndReopensPerPlan()
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db);
        var handler = new SoldPlanChannexHandler();
        var (service, connection, options) = await SoldServiceAsync(db, handler);
        var day = options.Today.ToDateTime(TimeOnly.MinValue);
        db.StayRestrictions.Add(new StayRestriction { RoomId = 1, StartDate = day, EndDate = day.AddDays(1), MinNights = 2 });
        db.StayDayClosures.Add(new StayDayClosure { RoomId = 1, Date = day.AddDays(2), StopSell = true });
        await db.SaveChangesAsync();
        await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);
        var soldId = handler.LastCreatedId!;
        string Date(int offset) => options.Today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // Tam senkron: bir stok + bir fiyat/kısıt çağrısı; stok yalnız oda tipi için.
        await service.PlanAsync(connection, true, default);
        var jobs = await TakeAriJobsAsync(db);
        Assert.Equal(new[] { ChannelSyncOperation.Availability, ChannelSyncOperation.RatesAndRestrictions }, jobs.Select(j => j.Operation));
        Assert.All(Values(jobs[0]), v => Assert.Equal(RoomTypeId, (string)v["room_type_id"]!));
        var rows = Values(jobs[1]);
        // 95 TL × %7,5 = 102,125 → 102 (misafir sitesiyle aynı RatePlanPricing.Apply), her kişi seçeneği için.
        Assert.Equal(new[] { (1, 9500L), (2, 9500L) }, Rates(Single(rows, NewRateId, "rates")));
        Assert.Equal(new[] { (1, 10200L), (2, 10200L) }, Rates(Single(rows, soldId, "rates")));
        foreach (var rate in new[] { NewRateId, soldId })
        {
            // Tam gönderim varsayılanları da açıkça gönderir; aynı değerli ardışık günler tek satırdır.
            Assert.Equal(new[] { (Date(0), Date(1), 2), (Date(2), Date(options.HorizonDays - 1), 1) },
                Fields(rows, rate, "min_stay_arrival").Select(r => ((string)r["date_from"]!, (string)r["date_to"]!, (int)r["min_stay_arrival"]!)).ToArray());
            Assert.Equal(new[] { (Date(0), Date(1), false), (Date(2), Date(2), true), (Date(3), Date(options.HorizonDays - 1), false) },
                Fields(rows, rate, "stop_sell").Select(r => ((string)r["date_from"]!, (string)r["date_to"]!, (bool)r["stop_sell"]!)).ToArray());
            Assert.All(new[] { "closed_to_arrival", "closed_to_departure", "max_stay" }, field => Assert.Single(Fields(rows, rate, field)));
        }

        // Yüzde değişikliği: yalnız o planın fiyatı (stok ve Standart gitmez).
        (await db.RatePlans.SingleAsync(p => p.Id == plan.Id)).AdjustmentPercent = 20m;
        await db.SaveChangesAsync();
        await service.PlanChangesAsync(connection, default);
        rows = Values(Assert.Single(await TakeAriJobsAsync(db)));
        Assert.Equal(new[] { (1, 11400L), (2, 11400L) }, Rates(Single(rows, soldId, "rates")));
        Assert.All(rows, r => Assert.Equal(soldId, (string)r["rate_plan_id"]!));

        // İşaret kalktı: plan silinmez, bütün takvimde stop_sell; fiyat gitmez.
        (await db.RatePlans.SingleAsync(p => p.Id == plan.Id)).SellOnChannels = false;
        await db.SaveChangesAsync();
        await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);
        await service.PlanChangesAsync(connection, default);
        rows = Values(Assert.Single(await TakeAriJobsAsync(db)));
        Assert.All(rows, r => Assert.Equal(soldId, (string)r["rate_plan_id"]!));
        Assert.DoesNotContain(rows, r => r.ContainsKey("rates"));
        var closed = Single(rows, soldId, "stop_sell");
        Assert.Equal((soldId, Date(0), Date(options.HorizonDays - 1), true),
            ((string)closed["rate_plan_id"]!, (string)closed["date_from"]!, (string)closed["date_to"]!, (bool)closed["stop_sell"]!));
        Assert.Equal(soldId, (await db.ChannelRoomTypeRatePlans.SingleAsync()).ExternalRatePlanId);
        Assert.Single(handler.Creates);

        // Yeniden işaretlendi: o planın bütün günleri yeniden gönderilir, stop_sell kalkar (oda kuralıyla kapalı gün hariç).
        (await db.RatePlans.SingleAsync(p => p.Id == plan.Id)).SellOnChannels = true;
        await db.SaveChangesAsync();
        await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);
        await service.PlanChangesAsync(connection, default);
        rows = Values(Assert.Single(await TakeAriJobsAsync(db)));
        Assert.All(rows, r => Assert.Equal(soldId, (string)r["rate_plan_id"]!));
        var reopened = Single(rows, soldId, "rates");
        Assert.Equal((Date(0), Date(options.HorizonDays - 1)), ((string)reopened["date_from"]!, (string)reopened["date_to"]!));
        Assert.Equal(new[] { (Date(0), Date(1), false), (Date(2), Date(2), true), (Date(3), Date(4), false) },
            rows.Where(r => r.ContainsKey("stop_sell")).Select(r => ((string)r["date_from"]!, (string)r["date_to"]!, (bool)r["stop_sell"]!))
                .OrderBy(r => r.Item1, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { (Date(0), Date(1), 2), (Date(2), Date(options.HorizonDays - 1), 1) },
            Fields(rows, soldId, "min_stay_arrival").Select(r => ((string)r["date_from"]!, (string)r["date_to"]!, (int)r["min_stay_arrival"]!)).ToArray());
        Assert.Single(handler.Creates);
    }

    [Fact]
    public async Task ReadbackChecksEverySoldPlanAndComparesStockOncePerRoomType()
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db);
        var handler = new SoldPlanChannexHandler();
        var (service, connection, options) = await SoldServiceAsync(db, handler);
        await service.ReconcileSoldRatePlansAsync(connection, automatic: true, default);
        await service.PlanAsync(connection, true, default);
        foreach (var job in await TakeAriJobsAsync(db)) handler.Apply(job.PayloadJson!);

        var result = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        Assert.Contains(result.Details!.Cells, c => c.RoomTypeTitle == "101 - Room 101 · Kahvaltı Dahil" && c.Field == "Kişi fiyatı"
            && c.Expected == "102,00 TL" && c.Status == ChannexReadbackCellStatus.Matched);
        Assert.DoesNotContain(result.Details.Cells, c => c.RoomTypeTitle.Contains('·') && c.Field == "Stok");

        // Satılan planın fiyatı Channex'te farklı: o plan etiketiyle hata, stok hatası yok.
        handler.Restrictions[(handler.LastCreatedId!, options.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))]["rates"] =
            new JsonArray(new JsonObject { ["occupancy"] = 1, ["rate"] = "101.00" }, new JsonObject { ["occupancy"] = 2, ["rate"] = "102.00" });
        result = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Equal($"{options.Today:yyyy-MM-dd} (fiyat planı #{plan.Id}): fiyat uyuşmuyor", Assert.Single(result.Errors));

        // Kapalı plan: fiyat beklenmez, stop_sell doğrulanır.
        (await db.RatePlans.SingleAsync(p => p.Id == plan.Id)).SellOnChannels = false;
        await db.SaveChangesAsync();
        await service.PlanChangesAsync(connection, default);
        foreach (var job in await TakeAriJobsAsync(db)) handler.Apply(job.PayloadJson!);
        Assert.Equal(ChannexReadbackStatus.Full, (await service.VerifyDetailedAsync(connection, default)).Status);
    }

    [Fact]
    public void FullSyncOfFourTypesWithFourSoldPlansOver500DaysStaysTwoCallsUnderTheRequestLimit()
    {
        var today = new DateOnly(2026, 11, 12);
        var room = new Room { Capacity = 4, BaseGuestCount = 2, ExtraGuestPrice = 150m };
        var days = new List<ChannexDay>();
        for (var type = 0; type < 4; type++)
        {
            var standard = Enumerable.Range(0, 500).Select(i =>
            {
                // En kötü durum: her gün farklı fiyat ve kısıt (sıkıştırılacak ardışık eşit gün yok).
                var price = 1000m + type * 10000 + i * 10;
                return new ChannexDay(PropertyId, $"room-{type}-0000-4000-8000-000000000000", $"rate-{type}-0000-4000-8000-000000000000",
                    today.AddDays(i), i % 3, price, ChannexAri.OccupancyRates(room, price), 1 + i % 3, i % 7 == 0, i % 5 == 0, i % 11 == 0,
                    i % 2 == 0 ? 14 : 0);
            }).ToList();
            days.AddRange(standard);
            for (var plan = 1; plan <= 4; plan++)
                days.AddRange(standard.Select(d => ChannexAri.PlanDay(d, $"plan-{type}-{plan}-000-4000-8000-000000000000", plan, -10m + plan * 7.5m, false)));
        }

        var batches = ChannexAri.Delta(days, [], today, full: true);

        Assert.Equal(new[] { "availability", "restrictions" }, batches.Select(b => b.Endpoint));
        var sizes = batches.Select(b => JsonSerializer.SerializeToUtf8Bytes(new { values = b.Values }).Length).ToArray();
        Assert.All(sizes, size => Assert.InRange(size, 1, 9_000_000 - 1));
        // Stok yalnız oda tipi başına; fiyat 4 tip × (Standart + 4 plan) × 500 gün.
        Assert.Equal(4 * 500, batches[0].Values.Count);
        Assert.Equal(4 * 5 * 500, batches[1].Values.Count(v => v.ContainsKey("rates")));
    }

    [Fact]
    public void SnapshotsWrittenBeforeSoldPlansReadAsStandardOpenDays()
    {
        const string legacy = "[{\"PropertyId\":\"p\",\"RoomTypeId\":\"r\",\"RatePlanId\":\"s\",\"Date\":\"2026-11-12\",\"Availability\":1,\"Rate\":100,\"Rates\":null,\"MinStayArrival\":1,\"ClosedToArrival\":false,\"ClosedToDeparture\":false,\"StopSell\":false,\"MaxStay\":0}]";
        var day = Assert.Single(JsonSerializer.Deserialize<List<ChannexDay>>(legacy)!);
        Assert.Equal(((int?)null, false), (day.LocalRatePlanId, day.PlanClosed));
        Assert.Empty(ChannexAri.Delta([day], [day], new DateOnly(2026, 11, 12), full: false));
    }

    [Theory]
    [InlineData("add-unsold", false)]
    [InlineData("add-sold", true)]
    [InlineData("unsold-percent", false)]
    [InlineData("sold-percent", true)]
    [InlineData("sold-note", false)]
    [InlineData("sold-name", true)]
    [InlineData("sold-board", true)]
    [InlineData("untick", true)]
    [InlineData("tick", true)]
    [InlineData("deactivate", true)]
    [InlineData("delete-sold", true)]
    [InlineData("delete-unsold", false)]
    [InlineData("mapping", true)]
    [InlineData("breakfast-box", true)]
    public async Task RatePlanWritesNotifyAriOnlyWhenTheyReachTheOta(string operation, bool expected)
    {
        await using var db = await DatabaseAsync();
        var sold = await SoldPlanAsync(db);
        var unsold = await SoldPlanAsync(db, "Esnek", 5m, null, sell: false);
        db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox);
        await db.SaveChangesAsync();
        switch (operation)
        {
            case "add-unsold": db.RatePlans.Add(new RatePlan { Name = "Yeni", AdjustmentPercent = -5, IsActive = true }); break;
            case "add-sold": db.RatePlans.Add(new RatePlan { Name = "Yeni", AdjustmentPercent = -5, IsActive = true, SellOnChannels = true }); break;
            case "unsold-percent": unsold.AdjustmentPercent = 9; break;
            case "sold-percent": sold.AdjustmentPercent = 9; break;
            case "sold-note": sold.IncludesNote = "Açıklama"; break;
            case "sold-name": sold.Name = "Yeni ad"; break;
            case "sold-board": sold.BoardType = BoardType.HalfBoard; break;
            case "untick": sold.SellOnChannels = false; break;
            case "tick": unsold.SellOnChannels = true; break;
            case "deactivate": sold.IsActive = false; break;
            case "delete-sold": db.RatePlans.Remove(sold); break;
            case "delete-unsold": db.RatePlans.Remove(unsold); break;
            case "mapping":
                db.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = (await db.ChannelRoomTypes.SingleAsync()).Id,
                    RatePlanId = sold.Id, ExternalRatePlanId = "sold-rate" });
                break;
            case "breakfast-box": (await db.Rooms.SingleAsync()).PriceIncludesBreakfast = true; break;
        }
        await db.SaveChangesAsync();
        var changes = await db.ChannelSyncOutbox.Where(j => j.AggregateType == "ari_change").ToListAsync();
        Assert.Equal(expected ? 1 : 0, changes.Count);
    }

    [Fact]
    public async Task InboundBookingOnASoldPlanFreezesThePlanAndAnUnknownPlanBooksAsStandardWithAnIssue()
    {
        await using var db = await DatabaseAsync();
        var plan = await SoldPlanAsync(db, "Kahvaltı Dahil İade Edilmez", -10m, board: null);
        plan.NonRefundable = true;
        (await db.Rooms.SingleAsync()).PriceIncludesBreakfast = true;
        db.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = (await db.ChannelRoomTypes.SingleAsync()).Id,
            RatePlanId = plan.Id, ExternalRatePlanId = "sold-rate" });
        await db.SaveChangesAsync();
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);

        await service.ReceiveAsync(1, Booking() with { Rooms = [Booking().Rooms[0] with { RatePlanId = "sold-rate" }] }, Options(), default);
        var sold = await db.Reservations.SingleAsync();
        // Pansiyon tipi boş planda etkin tip odanın kutusundan: Oda + Kahvaltı. İade edilmez plan koşul adını taşır.
        Assert.Equal(("Kahvaltı Dahil İade Edilmez", true, (BoardType?)BoardType.BedAndBreakfast, "Kahvaltı Dahil İade Edilmez"),
            (sold.RatePlanName, sold.NonRefundable, sold.BoardType, sold.CancellationPolicyName));
        Assert.Empty(await db.ChannelSyncIssues.Where(i => i.IssueType == ChannexBookingService.UnmappedRatePlanIssue).ToListAsync());

        // OTA tarafında türetilmiş plan: parent_rate_plan_id eşlemeye götürür (aynı tarih: çakışma olarak yine kaydedilir).
        var derived = Booking() with { RevisionId = Guid.NewGuid().ToString(), BookingId = Guid.NewGuid().ToString(),
            Rooms = [Booking().Rooms[0] with { RatePlanId = "ota-derived", ParentRatePlanId = "sold-rate" }] };
        await service.ReceiveAsync(1, derived, Options(), default);
        Assert.Equal("Kahvaltı Dahil İade Edilmez", (await db.Reservations.OrderByDescending(r => r.Id).FirstAsync()).RatePlanName);

        // Tanınmayan plan rezervasyonu düşürmez: Standart olarak kaydedilir, görünür uyarı açılır.
        var unknown = Booking() with { RevisionId = Guid.NewGuid().ToString(), BookingId = Guid.NewGuid().ToString(),
            Rooms = [Booking().Rooms[0] with { RatePlanId = "mystery-rate" }] };
        await service.ReceiveAsync(1, unknown, Options(), default);
        var standard = await db.Reservations.OrderByDescending(r => r.Id).FirstAsync();
        Assert.Equal(3, await db.Reservations.CountAsync());
        Assert.Equal(((string?)null, false, (BoardType?)null), (standard.RatePlanName, standard.NonRefundable, standard.BoardType));
        var issue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexBookingService.UnmappedRatePlanIssue);
        Assert.Equal(unknown.BookingId, issue.ExternalReference);
        Assert.Contains("mystery-rate", issue.Message);
    }

    [Fact]
    public async Task ModificationMovesAcrossPlansAndRefreshesTheFrozenPlan()
    {
        await using var db = await DatabaseAsync();
        var target = await AddModificationTargetAsync(db);
        var plan = await SoldPlanAsync(db, "Yarım Pansiyon", 20m, BoardType.HalfBoard);
        var targetType = await db.ChannelRoomTypes.SingleAsync(t => t.ExternalRoomTypeId == NewRoomTypeId);
        db.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = targetType.Id, RatePlanId = plan.Id,
            ExternalRatePlanId = "target-sold" });
        await db.SaveChangesAsync();
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        var reservation = await db.Reservations.SingleAsync();
        Assert.Null(reservation.RatePlanName);

        var modified = Modification() with { Rooms = [Modification().Rooms[0] with { RatePlanId = "target-sold" }] };
        handler.LatestBooking = modified;
        await service.ReceiveAsync(1, modified, Options(), default);
        reservation = await db.Reservations.SingleAsync();
        AssertMoved(reservation, reservation.Id, target.Id);
        Assert.Equal(("Yarım Pansiyon", false, (BoardType?)BoardType.HalfBoard), (reservation.RatePlanName, reservation.NonRefundable, reservation.BoardType));
        Assert.False((await db.ChannelBookingRevisions.SingleAsync(r => r.ExternalRevisionId == modified.RevisionId)).RequiresReview);

        // Aynı konaklama Standart plana döndü: dondurulan plan alanları temizlenir.
        var back = Modification() with { RevisionId = Guid.NewGuid().ToString() };
        handler.LatestBooking = back;
        await service.ReceiveAsync(1, back, Options(), default);
        reservation = await db.Reservations.SingleAsync();
        Assert.Equal(((string?)null, (BoardType?)null), (reservation.RatePlanName, reservation.BoardType));
        Assert.False((await db.ChannelBookingRevisions.SingleAsync(r => r.ExternalRevisionId == back.RevisionId)).RequiresReview);
    }

    private static async Task<List<ChannelSyncOutbox>> TakeAriJobsAsync(ApplicationDbContext db)
    {
        var jobs = await db.ChannelSyncOutbox.Where(j => j.Status != ChannelSyncStatus.Completed
            && (j.Operation == ChannelSyncOperation.Availability || j.Operation == ChannelSyncOperation.RatesAndRestrictions)
            && j.AggregateType != "ari_change").OrderBy(j => j.Id).ToListAsync();
        foreach (var job in jobs) { job.Status = ChannelSyncStatus.Completed; job.CompletedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync();
        return jobs;
    }

    private static List<JsonObject> Values(ChannelSyncOutbox job) =>
        JsonNode.Parse(job.PayloadJson!)!["Values"]!.AsArray().Select(v => v!.AsObject()).ToList();

    private static JsonObject Single(List<JsonObject> rows, string ratePlanId, string field) =>
        Assert.Single(rows, r => (string?)r["rate_plan_id"] == ratePlanId && r.ContainsKey(field));

    private static List<JsonObject> Fields(List<JsonObject> rows, string ratePlanId, string field) =>
        rows.Where(r => (string?)r["rate_plan_id"] == ratePlanId && r.ContainsKey(field))
            .OrderBy(r => (string)r["date_from"]!, StringComparer.Ordinal).ToList();

    private static (int, long)[] Rates(JsonObject row) =>
        row["rates"]!.AsArray().Select(r => ((int)r!["occupancy"]!, (long)r["rate"]!)).ToArray();

    // Durumlu sahte Channex: oda tipi + Standart kişi başı plan; rate plan oluşturma/güncelleme ve ARI yazıp geri okuma.
    private sealed class SoldPlanChannexHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (string RoomTypeId, JsonObject Attributes)> plans = new(StringComparer.OrdinalIgnoreCase);
        public int Channels { get; set; }
        public bool LoseNextCreate { get; set; }
        public bool FailReadsAfterLostCreate { get; set; }
        public bool FailReads { get; set; }
        public int Requests { get; private set; }
        public string? LastCreatedId { get; private set; }
        public List<JsonObject> Creates { get; } = [];
        public List<(string Id, JsonObject Body)> Puts { get; } = [];
        public Dictionary<(string Plan, string Date), JsonObject> Restrictions { get; } = new();
        public Dictionary<(string Room, string Date), long> Availability { get; } = new();

        public SoldPlanChannexHandler() => AddPlan(NewRateId, RoomTypeId, "IVA STANDARD 101", "per_person", 2);

        public void AddPlan(string id, string roomTypeId, string title, string sellMode, int? capacity) =>
            plans[id] = (roomTypeId, new JsonObject
            {
                ["title"] = title, ["currency"] = "TRY", ["sell_mode"] = sellMode, ["rate_mode"] = "manual",
                ["options"] = new JsonArray(Enumerable.Range(1, capacity ?? 1).Select(o =>
                    (JsonNode)new JsonObject { ["occupancy"] = o, ["is_primary"] = o == (capacity ?? 1), ["rate"] = "0.00" }).ToArray())
            });

        // Gönderilen ARI işini Channex'in saklayacağı biçimde uygular (fiyatlar ana birimde geri okunur).
        public void Apply(string payload)
        {
            var batch = JsonNode.Parse(payload)!.AsObject();
            foreach (var value in batch["Values"]!.AsArray().Select(v => v!.AsObject()))
            {
                var from = DateOnly.Parse((string)value["date_from"]!, CultureInfo.InvariantCulture);
                var to = DateOnly.Parse((string)value["date_to"]!, CultureInfo.InvariantCulture);
                for (var date = from; date <= to; date = date.AddDays(1))
                {
                    var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    if ((string)batch["Endpoint"]! == "availability")
                    {
                        Availability[((string)value["room_type_id"]!, key)] = (long)value["availability"]!;
                        continue;
                    }
                    var plan = (string)value["rate_plan_id"]!;
                    if (!Restrictions.TryGetValue((plan, key), out var stored))
                        Restrictions[(plan, key)] = stored = new JsonObject { ["min_stay_arrival"] = 1, ["closed_to_arrival"] = false,
                            ["closed_to_departure"] = false, ["stop_sell"] = false, ["max_stay"] = 0 };
                    foreach (var (name, node) in value)
                    {
                        if (name is "property_id" or "rate_plan_id" or "date_from" or "date_to") continue;
                        stored[name] = name == "rates"
                            ? new JsonArray(node!.AsArray().Select(r => (JsonNode)new JsonObject { ["occupancy"] = (int)r!["occupancy"]!,
                                ["rate"] = ((long)r["rate"]! / 100m).ToString("0.00", CultureInfo.InvariantCulture) }).ToArray())
                            : name == "rate" ? ((long)node! / 100m).ToString("0.00", CultureInfo.InvariantCulture) : node!.DeepClone();
                    }
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get)
            {
                if (FailReads && path is "room_types" or "rate_plans")
                    return Json(new { errors = new { code = "temporary_error" } }, HttpStatusCode.ServiceUnavailable);
                if (path == "properties/options")
                    return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
                if (path == $"properties/{PropertyId}")
                    return Json(new { data = new { id = PropertyId, attributes = new { acc_channels_count = Channels } } });
                if (path == "room_types")
                    return Json(new { data = new[] { new { id = RoomTypeId,
                        attributes = new { title = "101 - Room 101", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
                        relationships = new { property = new { data = new { id = PropertyId } } } } }, meta = new { total = 1 } });
                if (path == "rate_plans")
                    return Json(new { data = plans.Select(p => new { id = p.Key, attributes = p.Value.Attributes,
                        relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = p.Value.RoomTypeId } } } }).ToArray(),
                        meta = new { total = plans.Count } });
                if (path == "availability")
                    return Json(new { data = Availability.GroupBy(a => a.Key.Room).ToDictionary(g => g.Key, g => g.ToDictionary(a => a.Key.Date, a => a.Value)) });
                if (path == "restrictions")
                    return Json(new { data = Restrictions.GroupBy(r => r.Key.Plan).ToDictionary(g => g.Key, g => g.ToDictionary(r => r.Key.Date, r => r.Value)) });
                throw new InvalidOperationException("Unexpected GET " + path);
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (request.Method == HttpMethod.Post && path == "rate_plans")
            {
                var written = body["rate_plan"]!.AsObject();
                var id = Guid.NewGuid().ToString("D");
                var attributes = (JsonObject)written.DeepClone();
                attributes.Remove("property_id");
                attributes.Remove("room_type_id");
                plans[id] = ((string)written["room_type_id"]!, attributes);
                Creates.Add((JsonObject)written.DeepClone());
                LastCreatedId = id;
                if (LoseNextCreate)
                {
                    LoseNextCreate = false;
                    FailReads = FailReadsAfterLostCreate;
                    throw new HttpRequestException("response lost after accepted create");
                }
                return Json(new { data = new { id } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("rate_plans/", StringComparison.Ordinal))
            {
                var id = path["rate_plans/".Length..];
                var written = body["rate_plan"]!.AsObject();
                Puts.Add((id, (JsonObject)written.DeepClone()));
                var (roomTypeId, attributes) = plans[id];
                foreach (var (name, node) in written)
                    if (name is not ("property_id" or "room_type_id")) attributes[name] = node?.DeepClone();
                plans[id] = (roomTypeId, attributes);
                return Json(new { data = new { id } });
            }
            if (request.Method == HttpMethod.Post && path is "availability" or "restrictions")
                return Json(new { data = new { } });
            throw new InvalidOperationException($"Unexpected {request.Method} {path}");
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
