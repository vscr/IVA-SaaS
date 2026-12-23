using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexStayRestrictionTests
{
    private static readonly DateOnly Today = new(2026, 10, 7);
    private const string Property = "11111111-1111-4111-8111-111111111111";
    private const string RoomType = "22222222-2222-4222-8222-222222222222";
    private const string RatePlan = "33333333-3333-4333-8333-333333333333";

    private static ChannexDay Day(int offset = 0, int minStay = 1, bool cta = false, bool ctd = false,
        int availability = 2, decimal rate = 100m, string roomType = RoomType, string ratePlan = RatePlan) =>
        new(Property, roomType, ratePlan, Today.AddDays(offset), availability, rate,
            MinStayArrival: minStay, ClosedToArrival: cta, ClosedToDeparture: ctd);

    [Fact]
    public void RestrictionChangesSendOnlyTheirOwnFieldsAndRatePlan()
    {
        var before = Day();
        var after = Day(minStay: 3, cta: true, ctd: true);
        var batches = ChannexAri.Delta([after], [before], Today, false);

        Assert.All(batches, b => Assert.Equal("restrictions", b.Endpoint));
        var fields = batches.SelectMany(b => b.Values).ToList();
        Assert.Equal(3, fields.Count);
        Assert.Equal(3, Convert.ToInt32(Assert.Single(fields, v => v.ContainsKey("min_stay_arrival"))["min_stay_arrival"]));
        Assert.True(Convert.ToBoolean(Assert.Single(fields, v => v.ContainsKey("closed_to_arrival"))["closed_to_arrival"]));
        Assert.True(Convert.ToBoolean(Assert.Single(fields, v => v.ContainsKey("closed_to_departure"))["closed_to_departure"]));
        Assert.All(fields, value =>
        {
            Assert.Equal(RatePlan, value["rate_plan_id"]);
            Assert.Equal(Today.ToString("yyyy-MM-dd"), value["date_from"]);
            Assert.DoesNotContain("rate", value.Keys);
            Assert.DoesNotContain("rates", value.Keys);
            Assert.DoesNotContain("availability", value.Keys);
        });
    }

    [Fact]
    public void DeletingRestrictionSendsExplicitResets()
    {
        var old = Day(minStay: 4, cta: true, ctd: true);
        var fields = ChannexAri.Delta([Day()], [old], Today, false).SelectMany(b => b.Values).ToList();

        Assert.Equal(1, Convert.ToInt32(Assert.Single(fields, v => v.ContainsKey("min_stay_arrival"))["min_stay_arrival"]));
        Assert.False(Convert.ToBoolean(Assert.Single(fields, v => v.ContainsKey("closed_to_arrival"))["closed_to_arrival"]));
        Assert.False(Convert.ToBoolean(Assert.Single(fields, v => v.ContainsKey("closed_to_departure"))["closed_to_departure"]));
    }

    [Fact]
    public void RateStockAndRestrictionChangesCoexistWithoutOverwritingFields()
    {
        var batches = ChannexAri.Delta([Day(minStay: 2, cta: true, availability: 0, rate: 150m)], [Day()], Today, false);
        Assert.Equal(2, batches.Count);
        var stock = Assert.Single(batches.Single(b => b.Endpoint == "availability").Values);
        Assert.Equal(0L, stock["availability"]);
        Assert.DoesNotContain("min_stay_arrival", stock.Keys);
        Assert.DoesNotContain("rate", stock.Keys);
        var rates = Assert.Single(batches, b => b.Endpoint == "restrictions").Values;
        Assert.Equal(3, rates.Count);
        Assert.Single(rates, r => r.ContainsKey("rate"));
        Assert.Single(rates, r => r.ContainsKey("min_stay_arrival"));
        Assert.Single(rates, r => r.ContainsKey("closed_to_arrival"));
        Assert.All(rates, r => Assert.DoesNotContain("availability", r.Keys));
    }

    [Fact]
    public void DatesAndRoomTypesStaySeparateAndSnapshotRoundTripIsStable()
    {
        var current = new[] { Day(minStay: 3), Day(1, minStay: 3), Day(2),
            Day(roomType: "44444444-4444-4444-8444-444444444444", ratePlan: "55555555-5555-4555-8555-555555555555", minStay: 5) };
        var first = ChannexAri.Delta(current, current.Select(d => d with { MinStayArrival = 1 }).ToArray(), Today, false)
            .SelectMany(b => b.Values).Where(v => v.ContainsKey("min_stay_arrival")).ToList();
        Assert.Equal(2, first.Count);
        Assert.Contains(first, v => Equals(v["date_from"], "2026-10-07") && Equals(v["date_to"], "2026-10-08") && Equals(v["min_stay_arrival"], 3));
        Assert.Contains(first, v => Equals(v["date_from"], "2026-10-07") && Equals(v["date_to"], "2026-10-07") && Equals(v["min_stay_arrival"], 5));

        var restored = JsonSerializer.Deserialize<List<ChannexDay>>(JsonSerializer.Serialize(current))!;
        Assert.Empty(ChannexAri.Delta(current, restored, Today, false));
    }

    [Fact]
    public void StopSellAndMaxStaySendOnlyTheirOwnFieldsAndResetWhenRemoved()
    {
        var set = ChannexAri.Delta([Day() with { StopSell = true, MaxStay = 5 }], [Day()], Today, false);
        var values = Assert.Single(set, b => b.Endpoint == "restrictions").Values;
        Assert.DoesNotContain(set, b => b.Endpoint == "availability");
        Assert.Equal(2, values.Count);
        Assert.True(Convert.ToBoolean(Assert.Single(values, v => v.ContainsKey("stop_sell"))["stop_sell"]));
        Assert.Equal(5, Convert.ToInt32(Assert.Single(values, v => v.ContainsKey("max_stay"))["max_stay"]));
        Assert.All(values, v =>
        {
            Assert.Equal(RatePlan, v["rate_plan_id"]);
            Assert.DoesNotContain("rate", v.Keys);
            Assert.DoesNotContain("min_stay_arrival", v.Keys);
            Assert.DoesNotContain("closed_to_arrival", v.Keys);
        });

        // Kural kalkınca varsayılan açıkça gönderilir: stop_sell=false, max_stay=0 (sınır yok).
        var reset = ChannexAri.Delta([Day()], [Day() with { StopSell = true, MaxStay = 5 }], Today, false).SelectMany(b => b.Values).ToList();
        Assert.Equal(2, reset.Count);
        Assert.False(Convert.ToBoolean(Assert.Single(reset, v => v.ContainsKey("stop_sell"))["stop_sell"]));
        Assert.Equal(0, Convert.ToInt32(Assert.Single(reset, v => v.ContainsKey("max_stay"))["max_stay"]));

        // Yalnız değer değişirse yalnız o alan gider; değişiklik yoksa istek yok.
        var changed = ChannexAri.Delta([Day() with { StopSell = true, MaxStay = 3 }], [Day() with { StopSell = true, MaxStay = 5 }], Today, false)
            .SelectMany(b => b.Values).ToList();
        Assert.Equal(3, Convert.ToInt32(Assert.Single(changed)["max_stay"]));
        Assert.Empty(ChannexAri.Delta([Day() with { StopSell = true, MaxStay = 5 }], [Day() with { StopSell = true, MaxStay = 5 }], Today, false));
        Assert.Empty(ChannexAri.Delta([Day()], [Day()], Today, false));
        Assert.Throws<ChannexStagingException>(() => ChannexAri.Delta([Day() with { MaxStay = -1 }], [Day()], Today, false));
    }

    [Fact]
    public void StopSellAndMaxStayCompressIntoRangesPerRatePlan()
    {
        const string otherType = "44444444-4444-4444-8444-444444444444";
        const string otherPlan = "55555555-5555-4555-8555-555555555555";
        var current = new[]
        {
            Day(0) with { StopSell = true, MaxStay = 4 }, Day(1) with { StopSell = true, MaxStay = 4 }, Day(2) with { StopSell = true, MaxStay = 7 },
            Day(3), Day(0, roomType: otherType, ratePlan: otherPlan) with { StopSell = true }
        };
        var previous = current.Select(d => d with { StopSell = false, MaxStay = 0 }).ToArray();
        var values = ChannexAri.Delta(current, previous, Today, false).SelectMany(b => b.Values).ToList();

        var stops = values.Where(v => v.ContainsKey("stop_sell")).ToList();
        Assert.Equal(2, stops.Count);
        Assert.Contains(stops, v => Equals(v["rate_plan_id"], RatePlan) && Equals(v["date_from"], "2026-10-07") && Equals(v["date_to"], "2026-10-09"));
        Assert.Contains(stops, v => Equals(v["rate_plan_id"], otherPlan) && Equals(v["date_from"], "2026-10-07") && Equals(v["date_to"], "2026-10-07"));
        var maxima = values.Where(v => v.ContainsKey("max_stay")).ToList();
        Assert.Equal(2, maxima.Count);
        Assert.Contains(maxima, v => Equals(v["date_from"], "2026-10-07") && Equals(v["date_to"], "2026-10-08") && Convert.ToInt32(v["max_stay"]) == 4);
        Assert.Contains(maxima, v => Equals(v["date_from"], "2026-10-09") && Equals(v["date_to"], "2026-10-09") && Convert.ToInt32(v["max_stay"]) == 7);
    }

    [Fact]
    public void FullSyncStaysTwoCallsAndSendsTheWholeStopSellAndMaxStayCalendar()
    {
        var current = Enumerable.Range(0, 30).Select(i => Day(i) with { StopSell = i is >= 5 and < 8, MaxStay = i < 10 ? 6 : 0 }).ToArray();
        var batches = ChannexAri.Delta(current, [], Today, true);

        Assert.Equal(new[] { "availability", "restrictions" }, batches.Select(b => b.Endpoint).ToArray());
        var values = batches[1].Values;
        // Tam gönderim varsayılanları da açıkça gönderir (uzaktaki bilinmeyen değeri onarmak için); ardışık eşit günler sıkışır.
        var stop = values.Where(v => v.ContainsKey("stop_sell"))
            .Select(v => ((string)v["date_from"], (string)v["date_to"], Convert.ToBoolean(v["stop_sell"]))).ToArray();
        Assert.Equal(new[] { ("2026-10-07", "2026-10-11", false), ("2026-10-12", "2026-10-14", true), ("2026-10-15", "2026-11-05", false) }, stop);
        var max = values.Where(v => v.ContainsKey("max_stay"))
            .Select(v => ((string)v["date_from"], (string)v["date_to"], Convert.ToInt32(v["max_stay"]))).ToArray();
        Assert.Equal(new[] { ("2026-10-07", "2026-10-16", 6), ("2026-10-17", "2026-11-05", 0) }, max);
        Assert.Equal(("2026-10-07", "2026-11-05", 1), Assert.Single(values.Where(v => v.ContainsKey("min_stay_arrival"))
            .Select(v => ((string)v["date_from"], (string)v["date_to"], Convert.ToInt32(v["min_stay_arrival"])))));
    }

    [Fact]
    public void IncrementalDeltaSendsOnlyChangedStayFieldsButAnUnknownDaySendsAllFive()
    {
        var before = new[] { Day(), Day(1) };
        // Bilinen gün: yalnız değişen alan.
        var changed = ChannexAri.Delta([Day() with { ClosedToArrival = true }, Day(1)], before, Today, false).SelectMany(b => b.Values).ToList();
        Assert.True(Convert.ToBoolean(Assert.Single(changed)["closed_to_arrival"]));
        // IVA'nın önceki değeri bilmediği gün (ufka yeni giren gün, yeni plan): beş alan varsayılanlarla gider.
        var unknown = ChannexAri.Delta([Day(), Day(1), Day(2)], before, Today, false).Single(b => b.Endpoint == "restrictions").Values
            .Where(v => !v.ContainsKey("rate")).ToList();
        string[] stayFields = ["closed_to_arrival", "closed_to_departure", "max_stay", "min_stay_arrival", "stop_sell"];
        Assert.Equal(stayFields, unknown.Select(v => v.Keys.Single(stayFields.Contains)).Order().ToArray());
        Assert.All(unknown, v => Assert.Equal(("2026-10-09", "2026-10-09"), ((string)v["date_from"], (string)v["date_to"])));
    }

    [Fact]
    public void SnapshotWrittenBeforeStopSellAndMaxStayExistedSendsNothingUntilARuleIsSet()
    {
        var current = new[] { Day(), Day(1, minStay: 2) };
        var legacy = JsonNode.Parse(JsonSerializer.Serialize(current))!.AsArray();
        foreach (var day in legacy) { day!.AsObject().Remove("StopSell"); day.AsObject().Remove("MaxStay"); }
        var restored = JsonSerializer.Deserialize<List<ChannexDay>>(legacy.ToJsonString())!;

        Assert.All(restored, d => Assert.Equal((false, 0), (d.StopSell, d.MaxStay)));
        Assert.Empty(ChannexAri.Delta(current, restored, Today, false));
        var values = ChannexAri.Delta([current[0] with { StopSell = true }, current[1]], restored, Today, false).SelectMany(b => b.Values).ToList();
        Assert.True(Convert.ToBoolean(Assert.Single(values)["stop_sell"]));
    }

    [Fact]
    public void InvalidRateDoesNotSuppressRestrictionOrStockUpdates()
    {
        var after = Day(minStay: 2, ctd: true, availability: 0) with { Rate = 0m };
        var batches = ChannexAri.Delta([after], [Day()], Today, false);
        Assert.Equal(2, batches.Count);
        Assert.Contains(batches, b => b.Endpoint == "availability");
        var values = batches.Single(b => b.Endpoint == "restrictions").Values;
        Assert.Equal(2, values.Count);
        Assert.DoesNotContain(values, v => v.ContainsKey("rate") || v.ContainsKey("rates"));
    }
}
