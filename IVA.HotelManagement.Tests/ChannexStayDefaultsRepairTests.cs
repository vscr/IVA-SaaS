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

/// <summary>
/// Kanal kesintisi (20.11.2026, channex-test2 / defne-villa): geri okuma "konaklama kısıtları uyuşmuyor" diyordu, çünkü
/// (1) tam gönderim varsayılan kısıtları (1/false/false/false/0) hiç göndermiyordu, uzaktaki bilinmeyen değer onarılamıyordu;
/// (2) Channex stoğu 0 olan gecede stop_sell'i true okur (boşaltılmış tipler, dolu gece) ve bu uyuşmazlık sayılıyordu.
/// </summary>
public sealed partial class ChannexIntegrationTests
{
    private const string LegacyRoomTypeId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    private const string LegacyPlanId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

    [Fact]
    public void FullSyncSendsEveryStayDefaultExplicitlyOnePerPlanAndField()
    {
        var days = Enumerable.Range(0, 500).Select(i => Day(i)).ToArray();
        var restrictions = ChannexAri.Delta(days, days, Today, true).Single(b => b.Endpoint == "restrictions").Values;

        var expected = new Dictionary<string, object>
        {
            ["min_stay_arrival"] = 1, ["closed_to_arrival"] = false, ["closed_to_departure"] = false, ["stop_sell"] = false, ["max_stay"] = 0
        };
        foreach (var (field, value) in expected)
        {
            var row = Assert.Single(restrictions, v => v.ContainsKey(field));
            Assert.Equal(value, row[field]);
            Assert.Equal((Today.ToString("yyyy-MM-dd"), Today.AddDays(499).ToString("yyyy-MM-dd")), ((string)row["date_from"], (string)row["date_to"]));
        }
        // 500 gün × 5 alan beş satıra sıkışır: istek sayısı değişmez (bir stok + bir fiyat/kısıt çağrısı).
        Assert.Equal(6, restrictions.Count);
        Assert.Equal(new[] { "availability", "restrictions" }, ChannexAri.Delta(days, [], Today, true).Select(b => b.Endpoint));
    }

    [Fact]
    public void EmptiedTypeCarriesStockOnlyAndARefilledTypeIsSentInFull()
    {
        var empty = Day() with { Rate = null, Availability = 0, StockOnly = true };
        var batch = Assert.Single(ChannexAri.Delta([empty], [], Today, true));
        Assert.Equal("availability", batch.Endpoint);
        Assert.Equal(0L, Assert.Single(batch.Values)["availability"]);

        // Tipe yeniden oda gelince (önceki gün yalnız stok) fiyat ve beş kısıt alanı tam gider.
        var refilled = ChannexAri.Delta([Day()], [empty], Today, false).Single(b => b.Endpoint == "restrictions").Values;
        Assert.Equal(6, refilled.Count);
    }

    [Fact]
    public async Task FullSyncRepairsRemoteStayDriftAndReadbackThenReportsFull()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        // channex-test2 gibi: odaları başka tipe taşınmış, Channex'te kalan eski tek odalı tip (eşleme ve uzak kayıt korunur).
        (await db.ChannelPropertyMappings.SingleAsync()).RoomTypes.Add(new ChannelRoomType
        {
            Code = "201", Title = "Twin Room 1", ExternalRoomTypeId = LegacyRoomTypeId, ExternalRatePlanId = LegacyPlanId,
            RatePlanDisplayName = "IVA STANDARD 201", IsActive = true
        });
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 3;
        var channex = new StayDriftChannex(options.Today);
        string Date(int offset) => options.Today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        // IVA'nın bilmediği uzak değerler (eski deneme / elle değişiklik).
        channex.Set(NewRateId, Date(0), "min_stay_arrival", 3);
        channex.Set(NewRateId, Date(1), "closed_to_arrival", true);
        channex.Set(NewRateId, Date(2), "max_stay", 5);
        channex.Set(LegacyPlanId, Date(0), "min_stay_arrival", 2);
        using var http = new HttpClient(channex);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);

        // Gönderim öncesi geri okuma uyuşmazlığı alan, tip ve değerle söyler.
        var before = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Failed, before.Status);
        Assert.Contains($"{Date(0)} · 101 - Room 101: konaklama kısıtları uyuşmuyor (min_stay_arrival beklenen 1, okunan 3)", before.Summary);
        Assert.Contains("closed_to_arrival beklenen false, okunan true", before.Summary);
        Assert.Contains("max_stay beklenen 0, okunan 5", before.Summary);
        // Boşaltılmış eski tip yalnız stokla karşılaştırılır; onun kısıtı (ve stok 0'da okunan stop_sell) uyuşmazlık değildir.
        Assert.DoesNotContain("Twin Room 1", before.Summary);
        Assert.Contains(before.Details!.Cells, c => c.RatePlanId == NewRateId && c.Field == "En az gece"
            && c.Status == ChannexReadbackCellStatus.Mismatch && c.Expected == "1" && c.Actual == "3");

        await service.PlanAsync(connection, true, default);
        foreach (var job in await db.ChannelSyncOutbox.Where(j => j.Status != ChannelSyncStatus.Completed).ToListAsync())
            job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.Null(await service.SendPendingAsync(connection, default));

        // Tam gönderim varsayılanları açıkça gönderdi; boş tipe yalnız stok 0 gitti.
        var restrictionRows = channex.Posted.Where(p => p.Path == "restrictions").SelectMany(p => p.Values).ToList();
        foreach (var field in new[] { "min_stay_arrival", "closed_to_arrival", "closed_to_departure", "stop_sell", "max_stay" })
            Assert.Contains(restrictionRows, v => (string?)v["rate_plan_id"] == NewRateId && v[field] != null
                && (string)v["date_from"]! == Date(0) && (string)v["date_to"]! == Date(2));
        Assert.DoesNotContain(restrictionRows, v => (string?)v["rate_plan_id"] == LegacyPlanId);
        Assert.Contains(channex.Posted.Where(p => p.Path == "availability").SelectMany(p => p.Values),
            v => (string?)v["room_type_id"] == LegacyRoomTypeId && (int)v["availability"]! == 0);

        var after = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Full, after.Status);
        Assert.Null(after.Summary);
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.Contains(after.Details!.Cells, c => c.RoomTypeId == LegacyRoomTypeId && c.Status == ChannexReadbackCellStatus.NotApplicable);
    }

    [Fact]
    public async Task ZeroStockNightReadsStopSellTrueWithoutFailingTheReadback()
    {
        // defne-villa: tek odalı tip bugün dolu (stok 0); Channex o gecede stop_sell=true okur.
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        var options = Options(); options.HorizonDays = 3;
        var today = options.Today.ToDateTime(TimeOnly.MinValue);
        db.BlockedDates.Add(new BlockedDate { RoomId = 1, StartDate = today, EndDate = today.AddDays(1) });
        await db.SaveChangesAsync();
        var channex = new StayDriftChannex(options.Today);
        using var http = new HttpClient(channex);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);

        await service.PlanAsync(connection, true, default);
        foreach (var job in await db.ChannelSyncOutbox.Where(j => j.Status != ChannelSyncStatus.Completed).ToListAsync())
            job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.Null(await service.SendPendingAsync(connection, default));

        var result = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        var stop = Assert.Single(result.Details!.Cells, c => c.Field == "Satış durdurma" && c.Date == options.Today);
        Assert.Equal((ChannexReadbackCellStatus.ClosedByStock, "Açık", "Kapalı"), (stop.Status, stop.Expected, stop.Actual));
        Assert.False(stop.NeedsAttention);

        // Stoğu açık bir gecede okunan stop_sell=true ise gerçek uyuşmazlıktır.
        channex.Set(NewRateId, options.Today.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "stop_sell", true);
        var failed = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.Failed, failed.Status);
        Assert.Contains("stop_sell beklenen false, okunan true", failed.Summary);
    }

    /// <summary>Durumlu sahte Channex: bir satılan tip (kişi başı plan 1–2, birincil 2) ve bir eski boş tip. ARI yazımları
    /// kısmi işlenir (yalnız satırdaki alan); okumada stoğu 0 olan gecede stop_sell=true döner (canlı Channex davranışı).</summary>
    private sealed class StayDriftChannex(DateOnly today) : HttpMessageHandler
    {
        private readonly Dictionary<(string Id, string Date), int> stock = new();
        private readonly Dictionary<(string Id, string Date), JsonObject> cells = new();
        public List<(string Path, List<JsonObject> Values)> Posted { get; } = [];

        public void Set(string ratePlanId, string date, string field, JsonNode value) => Cell(ratePlanId, date)[field] = value;

        private JsonObject Cell(string ratePlanId, string date)
        {
            if (!cells.TryGetValue((ratePlanId, date), out var cell))
                cells[(ratePlanId, date)] = cell = new JsonObject
                {
                    ["min_stay_arrival"] = 1, ["closed_to_arrival"] = false, ["closed_to_departure"] = false,
                    ["stop_sell"] = false, ["max_stay"] = 0
                };
            return cell;
        }

        private static string RoomOf(string ratePlanId) => ratePlanId == LegacyPlanId ? LegacyRoomTypeId : RoomTypeId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            var dates = Enumerable.Range(0, 3).Select(i => today.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
            if (request.Method == HttpMethod.Post)
            {
                var values = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["values"]!.AsArray()
                    .Select(v => v!.DeepClone().AsObject()).ToList();
                Posted.Add((path, values));
                foreach (var value in values)
                    for (var date = DateOnly.Parse((string)value["date_from"]!); date <= DateOnly.Parse((string)value["date_to"]!); date = date.AddDays(1))
                    {
                        var key = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (path == "availability") stock[((string)value["room_type_id"]!, key)] = (int)value["availability"]!;
                        else
                            foreach (var (name, field) in value)
                                if (name == "rates")
                                    Cell((string)value["rate_plan_id"]!, key)["rates"] = new JsonArray(field!.AsArray().Select(r => (JsonNode)new JsonObject
                                    {
                                        ["occupancy"] = (int)r!["occupancy"]!,
                                        ["rate"] = ((long)r["rate"]! / 100m).ToString("0.00", CultureInfo.InvariantCulture)
                                    }).ToArray());
                                else if (name is not ("property_id" or "rate_plan_id" or "date_from" or "date_to"))
                                    Cell((string)value["rate_plan_id"]!, key)[name] = field!.DeepClone();
                    }
                return Json(new JsonObject { ["data"] = new JsonObject() });
            }
            JsonNode response = path switch
            {
                "properties/options" => JsonSerializer.SerializeToNode(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } })!,
                "room_types" => JsonSerializer.SerializeToNode(new { data = new[] { Room(RoomTypeId), Room(LegacyRoomTypeId) }, meta = new { total = 2 } })!,
                "rate_plans" => JsonSerializer.SerializeToNode(new { data = new[] { Plan(NewRateId, RoomTypeId), Plan(LegacyPlanId, LegacyRoomTypeId) }, meta = new { total = 2 } })!,
                "availability" => new JsonObject { ["data"] = new JsonObject(new[] { RoomTypeId, LegacyRoomTypeId }.Select(room =>
                    new KeyValuePair<string, JsonNode?>(room, new JsonObject(dates.Select(d =>
                        new KeyValuePair<string, JsonNode?>(d, stock.GetValueOrDefault((room, d), 1))))))) },
                "restrictions" => new JsonObject { ["data"] = new JsonObject(new[] { NewRateId, LegacyPlanId }.Select(plan =>
                    new KeyValuePair<string, JsonNode?>(plan, new JsonObject(dates.Select(d =>
                    {
                        var read = Cell(plan, d).DeepClone().AsObject();
                        // Canlı gözlem (SampleHouse 15.09.2026): stoğu 0 olan gecede Channex stop_sell'i true okur.
                        if (stock.GetValueOrDefault((RoomOf(plan), d), 1) == 0) read["stop_sell"] = true;
                        return new KeyValuePair<string, JsonNode?>(d, read);
                    }))))) },
                _ => throw new InvalidOperationException("Unexpected endpoint: " + path)
            };
            return Json(response);
        }

        private static object Room(string id) => new
        {
            id, attributes = new { title = "Room", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };

        private static object Plan(string id, string roomTypeId) => new
        {
            id, attributes = new { title = "IVA STANDARD", currency = "TRY", sell_mode = "per_person", rate_mode = "manual",
                options = new[] { new { occupancy = 1, is_primary = false, rate = "0.00" }, new { occupancy = 2, is_primary = true, rate = "0.00" } } },
            relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = roomTypeId } } }
        };

        private static HttpResponseMessage Json(JsonNode value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(value.ToJsonString()) };
    }
}
