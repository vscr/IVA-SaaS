using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    private static readonly DateOnly Today = new(2026, 9, 12);
    private const string PropertyId = "11111111-1111-1111-1111-111111111111";
    private const string RoomTypeId = "22222222-2222-2222-2222-222222222222";
    private const string BookingId = "33333333-3333-3333-3333-333333333333";
    private const string RevisionId = "44444444-4444-4444-4444-444444444444";
    private const string OldRateId = "55555555-5555-5555-5555-555555555555";
    private const string NewRateId = "66666666-6666-4666-8666-666666666666";
    private const string NewRoomTypeId = "77777777-7777-4777-8777-777777777777";
    private static ChannexDay Day(int offset = 0, int availability = 1, decimal rate = 1500.25m) => new(PropertyId, RoomTypeId, "rate", Today.AddDays(offset), availability, rate);

    [Fact]
    public void PriceChangeDoesNotOverwriteMinimumStayOrClosures()
    {
        var batch = Assert.Single(ChannexAri.Delta([Day(rate: 1600)], [Day()], Today, false));
        Assert.Equal("restrictions", batch.Endpoint);
        var value = Assert.Single(batch.Values);
        Assert.Equal(160000L, value["rate"]);
        Assert.DoesNotContain("min_stay_arrival", value.Keys);
        Assert.DoesNotContain("stop_sell", value.Keys);
        Assert.DoesNotContain("availability", value.Keys);
    }

    [Fact]
    public void BookingChangeOnlyPushesAvailability()
    {
        var batch = Assert.Single(ChannexAri.Delta([Day(availability: 0)], [Day()], Today, false));
        Assert.Equal("availability", batch.Endpoint);
        Assert.DoesNotContain("rate", batch.Values[0].Keys);
    }

    [Fact]
    public void UnchangedSnapshotProducesNoRequests() => Assert.Empty(ChannexAri.Delta([Day()], [Day()], Today, false));

    [Fact]
    public void PeriodicFullPushStillQueuesRequestsForUnchangedInventory()
    {
        var inventory = new[] { Day() };
        var batches = ChannexAri.Delta(inventory, inventory, Today, true);
        Assert.Equal(new[] { "availability", "restrictions" }, batches.Select(batch => batch.Endpoint));
    }

    [Fact]
    public void EqualConsecutiveDatesCompressButGapsDoNot()
    {
        var batches = ChannexAri.Delta([Day(), Day(1), Day(3)], [], Today, true);
        // Tam gönderimde fiyatın yanında beş konaklama alanı da (varsayılanlar dahil) gider; her alan aynı biçimde sıkışır.
        Assert.All(batches, batch => Assert.All(batch.Values.GroupBy(FieldOf), field =>
        {
            var rows = field.ToList();
            Assert.Equal(2, rows.Count);
            Assert.Equal("2026-09-13", rows[0]["date_to"]);
            Assert.Equal("2026-09-15", rows[1]["date_from"]);
        }));
        Assert.Equal(6, batches.Single(b => b.Endpoint == "restrictions").Values.GroupBy(FieldOf).Count());
    }

    private static readonly string[] AriKeys = ["property_id", "room_type_id", "rate_plan_id", "date_from", "date_to"];
    private static string FieldOf(Dictionary<string, object> value) => Assert.Single(value.Keys.Except(AriKeys));
    private static List<Dictionary<string, object>> RateRows(ChannexAriBatch batch) =>
        batch.Values.Where(v => v.ContainsKey("rate") || v.ContainsKey("rates")).ToList();

    [Fact]
    public void CertificationHorizonCanPlanFiveHundredDays()
    {
        var options = new ChannexOptions { ApiKey = "test-key", PropertyId = PropertyId, HorizonDays = 500 };
        options.Validate();
        options.HorizonDays = 501;
        Assert.Throws<ChannexStagingException>(options.Validate);

        var days = Enumerable.Range(0, 500).Select(i => Day(i) with { MinStayArrival = 2 }).ToArray();
        var batches = ChannexAri.Delta(days, [], Today, true);
        Assert.Equal(2, batches.Count);
        Assert.Contains(batches, batch => batch.Endpoint == "availability");
        Assert.Contains(batches, batch => batch.Endpoint == "restrictions");
        Assert.All(batches, batch =>
        {
            Assert.All(batch.Values, value =>
            {
                Assert.Equal("2026-09-12", value["date_from"]);
                Assert.Equal(Today.AddDays(499).ToString("yyyy-MM-dd"), value["date_to"]);
            });
        });
        // Fiyat + beş konaklama alanı, 500 gün tek satıra sıkışır (min_stay_arrival 2, diğerleri varsayılan).
        var restrictions = batches.Single(b => b.Endpoint == "restrictions").Values;
        Assert.Equal(6, restrictions.Count);
        Assert.Equal(2, restrictions.Single(v => v.ContainsKey("min_stay_arrival"))["min_stay_arrival"]);
        Assert.Equal(false, restrictions.Single(v => v.ContainsKey("stop_sell"))["stop_sell"]);
        Assert.Equal(0, restrictions.Single(v => v.ContainsKey("max_stay"))["max_stay"]);
    }

    [Fact]
    public void LargeFiveHundredDayOccupancyPushFitsEveryHttpRequest()
    {
        var days = new List<ChannexDay>();
        for (var type = 1; type <= 40; type++)
        {
            var roomId = $"00000000-0000-4000-8000-{type:000000000000}";
            var rateId = $"00000000-0000-4001-8000-{type:000000000000}";
            for (var offset = 0; offset < 500; offset++)
            {
                var rate = 1000m + offset;
                var options = Enumerable.Range(1, 18).Select(occupancy =>
                    new ChannexOccupancyRate(occupancy, rate + occupancy)).ToArray();
                days.Add(new ChannexDay(PropertyId, roomId, rateId, Today.AddDays(offset), 1,
                    rate + 1, options));
            }
        }

        var batches = ChannexAri.Delta(days, [], Today, true);
        Assert.Single(batches.Where(batch => batch.Endpoint == "availability"));
        var prices = batches.Where(batch => batch.Endpoint == "restrictions").ToList();
        Assert.True(prices.Count > 1);
        // Her gün kendi fiyat satırı; konaklama alanları (varsayılan) plan başına alan başına tek satıra sıkışır: 40 × 5.
        Assert.Equal(days.Count, prices.Sum(batch => RateRows(batch).Count));
        Assert.Equal(days.Count + 40 * 5, prices.Sum(batch => batch.Values.Count));
        Assert.All(batches, batch => Assert.InRange(
            JsonSerializer.SerializeToUtf8Bytes(new { values = batch.Values }).Length, 1, 8_999_999));
    }

    [Fact]
    public void PastDatesAreRemovedBothAtPlanningAndAtDelayedDelivery()
    {
        Assert.Empty(ChannexAri.Delta([Day(-1)], [], Today, true));
        var values = ChannexAri.Delta([Day(), Day(1)], [], Today, true)[0].Values;
        Assert.Equal("2026-09-13", ChannexSyncService.FilterPast(values, Today.AddDays(1))[0]["date_from"]);
        Assert.Empty(ChannexSyncService.FilterPast(values, Today.AddDays(3)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(10.001)]
    public void InvalidPriceIsRejected(decimal amount) => Assert.Throws<ChannexStagingException>(() => ChannexAri.ToMinor(amount));

    private static ChannexDay PerPersonDay(int offset = 0, decimal nightly = 1000m, decimal extra = 250m) =>
        new(PropertyId, RoomTypeId, "rate", Today.AddDays(offset), 1, nightly, [new(1, nightly), new(2, nightly), new(3, nightly + extra)]);

    [Fact]
    public void OccupancyRatesFollowIvaExtraGuestPricing()
    {
        var season = Today.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var room = new Room { Id = 1, RoomCode = "301", Capacity = 4, BaseGuestCount = 2, ExtraGuestPrice = 250, BasePrice = 1000,
            RoomPricings = [new RoomPricing { StartDate = season, EndDate = season, Price = 1200 }] };
        var type = Type(room);

        var day = ChannexAri.Calculate(PropertyId, type, [room], Today, [], [], perPerson: true);
        var peak = ChannexAri.Calculate(PropertyId, type, [room], Today.AddDays(1), [], [], perPerson: true);

        // Same rule as direct booking: nightly price + (adults above BaseGuestCount) × ExtraGuestPrice.
        Assert.Equal(new[] { 1, 2, 3, 4 }, day.Rates!.Select(r => r.Occupancy));
        Assert.Equal(new[] { 1000m, 1000m, 1250m, 1500m }, day.Rates!.Select(r => r.Rate));
        Assert.Equal(new[] { 1200m, 1200m, 1450m, 1700m }, peak.Rates!.Select(r => r.Rate));
        Assert.Equal(1000m, day.Rate);                          // primary (default) occupancy = nightly price
        Assert.Equal(2, ChannexAri.PrimaryOccupancy(room));
        Assert.Null(ChannexAri.Calculate(PropertyId, type, [room], Today, [], []).Rates);   // per_room keeps a scalar
    }

    [Fact]
    public void PerPersonDeltaSendsRatesArrayAndCompressesEqualDays()
    {
        var batch = ChannexAri.Delta([PerPersonDay(), PerPersonDay(1), PerPersonDay(2, extra: 300)], [], Today, true)
            .Single(b => b.Endpoint == "restrictions");

        var rates = RateRows(batch);
        Assert.Equal(2, rates.Count);
        Assert.All(batch.Values, v => Assert.DoesNotContain("rate", v.Keys));   // never a scalar rate for per_person plans
        var first = rates[0];
        Assert.Equal("2026-09-13", first["date_to"]);
        Assert.Equal("[{\"occupancy\":1,\"rate\":100000},{\"occupancy\":2,\"rate\":100000},{\"occupancy\":3,\"rate\":125000}]",
            JsonSerializer.Serialize(first["rates"]));
        Assert.Equal("2026-09-14", rates[1]["date_from"]);
    }

    [Fact]
    public void OccupancyOnlyPriceChangeIsPushedAndPersistedSnapshotRoundTrips()
    {
        Assert.Equal("restrictions", Assert.Single(ChannexAri.Delta([PerPersonDay(extra: 300)], [PerPersonDay()], Today, false)).Endpoint);
        var restored = JsonSerializer.Deserialize<List<ChannexDay>>(JsonSerializer.Serialize(new List<ChannexDay> { PerPersonDay() }))!;
        Assert.Empty(ChannexAri.Delta([PerPersonDay()], restored, Today, false));
        // A snapshot persisted before per-occupancy pricing carries no Rates: the full occupancy array is sent once.
        Assert.Single(ChannexAri.Delta([PerPersonDay()], [PerPersonDay() with { Rates = null }], Today, false));
    }

    [Fact]
    public void PerPersonRatesSurviveTheOutboxRoundTrip()
    {
        var batch = ChannexAri.Delta([PerPersonDay(), PerPersonDay(1)], [], Today, true).Single(b => b.Endpoint == "restrictions");
        var stored = JsonSerializer.Deserialize<ChannexAriBatch>(JsonSerializer.Serialize(batch))!;

        using var sent = JsonDocument.Parse(JsonSerializer.Serialize(new { values = ChannexSyncService.FilterPast(stored.Values, Today.AddDays(1)) }));

        var value = Assert.Single(sent.RootElement.GetProperty("values").EnumerateArray(), v => v.TryGetProperty("rates", out _));
        Assert.Equal("2026-09-13", value.GetProperty("date_from").GetString());
        Assert.False(value.TryGetProperty("rate", out _));
        Assert.Equal(new[] { 100000L, 100000L, 125000L }, value.GetProperty("rates").EnumerateArray().Select(r => r.GetProperty("rate").GetInt64()));
    }

    [Fact]
    public void InvalidOccupancyPriceWithholdsRatesButNotStock()
    {
        var batch = Assert.Single(ChannexAri.Delta([PerPersonDay(extra: 0.005m) with { Availability = 0 }], [PerPersonDay()], Today, false));
        Assert.Equal("availability", batch.Endpoint);
    }

    private static ChannelRoomType Type(params Room[] members) => new()
    {
        ExternalRoomTypeId = RoomTypeId, ExternalRatePlanId = "rate", Title = "Standart", Code = "STD",
        Members = members.Select(r => new ChannelRoomTypeMember { RoomId = r.Id, Room = r, IsActive = true }).ToList()
    };

    [Fact]
    public void PendingAndBlockedDatesOccupyRoomButCheckoutAndCancelledDoNot()
    {
        var room = new Room { Id = 1, RoomCode = "101", Capacity = 2, BasePrice = 100,
            RoomPricings = [new RoomPricing { StartDate = Today.ToDateTime(TimeOnly.MinValue), EndDate = Today.ToDateTime(TimeOnly.MinValue), Price = 200 }] };
        var type = Type(room);
        var members = new[] { room };
        var stay = new Reservation { RoomId = 1, CheckInDate = Today.ToDateTime(TimeOnly.MinValue), CheckOutDate = Today.AddDays(1).ToDateTime(TimeOnly.MinValue), Status = ReservationStatus.Pending };
        Assert.Equal(0, ChannexAri.Calculate(PropertyId, type, members, Today, [stay], []).Availability);
        Assert.Equal(200, ChannexAri.Calculate(PropertyId, type, members, Today, [stay], []).Rate);
        Assert.Equal(1, ChannexAri.Calculate(PropertyId, type, members, Today.AddDays(1), [stay], []).Availability);
        stay.Status = ReservationStatus.Cancelled;
        Assert.Equal(1, ChannexAri.Calculate(PropertyId, type, members, Today, [stay], []).Availability);
        Assert.Equal(0, ChannexAri.Calculate(PropertyId, type, members, Today, [], [new BlockedDate { RoomId = 1, StartDate = stay.CheckInDate, EndDate = stay.CheckOutDate }]).Availability);
    }

    [Fact]
    public void AvailabilityAggregatesFreeRoomsInTypeAndClamps()
    {
        var rooms = new[]
        {
            new Room { Id = 1, RoomCode = "101", Capacity = 2, BasePrice = 100 },
            new Room { Id = 2, RoomCode = "102", Capacity = 2, BasePrice = 100 },
            new Room { Id = 3, RoomCode = "103", Capacity = 2, BasePrice = 100 },
        };
        var type = Type(rooms);
        var stay = new Reservation { RoomId = 1, CheckInDate = Today.ToDateTime(TimeOnly.MinValue), CheckOutDate = Today.AddDays(1).ToDateTime(TimeOnly.MinValue), Status = ReservationStatus.Confirmed };
        var block = new BlockedDate { RoomId = 2, StartDate = stay.CheckInDate, EndDate = stay.CheckOutDate };
        Assert.Equal(1, ChannexAri.Calculate(PropertyId, type, rooms, Today, [stay], [block]).Availability);   // room1 booked, room2 blocked, room3 free
        Assert.Equal(3, ChannexAri.Calculate(PropertyId, type, rooms, Today.AddDays(5), [stay], [block]).Availability);
        Assert.Equal(100, ChannexAri.Calculate(PropertyId, type, rooms, Today, [stay], [block]).Rate);
    }

    [Fact]
    public void MismatchedMemberPricesAreRejected()
    {
        var rooms = new[]
        {
            new Room { Id = 1, RoomCode = "101", Capacity = 2, BasePrice = 100 },
            new Room { Id = 2, RoomCode = "102", Capacity = 2, BasePrice = 120 },
        };
        Assert.Throws<ChannexStagingException>(() => ChannexAri.Calculate(PropertyId, Type(rooms), rooms, Today, [], []));
    }

    [Fact]
    public async Task AckOccursAfterSaveAndReplayDoesNotDuplicateReservation()
    {
        await using var db = await DatabaseAsync();
        var ackCount = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(1, db.Reservations.Count());
            Assert.NotNull(db.ChannelBookingRevisions.Single().ProcessedAt);
            ackCount++;
            return Ok();
        }));
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.Equal(1, ackCount);
        Assert.NotNull((await db.ChannelBookingRevisions.SingleAsync()).AcknowledgedAt);
    }

    [Fact]
    public async Task StagingBookingCrsOfflineRevisionsApplyAndAckWithoutOtaAuthority()
    {
        await using var db = await DatabaseAsync();
        var acknowledgements = 0;
        var created = Booking() with { Ota = "Offline" };
        var modified = created with { RevisionId = Guid.NewGuid().ToString(), Status = "modified" };
        using var http = new HttpClient(new Handler(request =>
        {
            if (request.Method == HttpMethod.Get) return BookingHead(modified);
            acknowledgements++;
            return Ok();
        }));
        var service = Service(db, http);
        await service.ReceiveAsync(1, created, Options(), default);
        var reservation = await db.Reservations.SingleAsync();
        Assert.Equal(IVA.HotelManagement.Core.Enums.ReservationSources.Other, reservation.Source);
        Assert.Equal("crs-offline", (await db.ChannelBookingRevisions.SingleAsync()).OtaChannel);

        await service.ReceiveAsync(1, modified, Options(), default);
        Assert.Equal(IVA.HotelManagement.Core.Enums.ReservationStatus.Confirmed, reservation.Status);
        await service.ReceiveAsync(1, created with { RevisionId = Guid.NewGuid().ToString(), Status = "cancelled", Rooms = [] }, Options(), default);
        Assert.Equal(IVA.HotelManagement.Core.Enums.ReservationStatus.Cancelled, reservation.Status);
        Assert.Equal(3, acknowledgements);
        Assert.All(await db.ChannelBookingRevisions.ToListAsync(), r =>
        {
            Assert.NotNull(r.ProcessedAt);
            Assert.NotNull(r.AcknowledgedAt);
        });
    }

    [Fact]
    public async Task ProductionAppliesBookingCrsOfflineRevisionWhileChannexIsTheSource()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        var options = Options();
        options.Environment = ChannexEnvironment.Production;
        await Service(db, http).ReceiveAsync(1, Booking() with { Ota = "Offline" }, options, default);
        var revision = await db.ChannelBookingRevisions.SingleAsync();
        Assert.NotNull(revision.ProcessedAt);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.Equal(IVA.HotelManagement.Core.Enums.ReservationSources.Other, (await db.Reservations.SingleAsync()).Source);
    }

    [Fact]
    public async Task RevisionIsKeptAndNotWrittenWhileChannexIsNotTheSource()
    {
        await using var db = await DatabaseAsync();
        (await db.Tenants.SingleAsync()).ChannexWebhookEnabled = false;
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        await Service(db, http).ReceiveAsync(1, Booking() with { Ota = "Offline" }, Options(), default);
        var revision = await db.ChannelBookingRevisions.SingleAsync();
        Assert.Null(revision.ProcessedAt);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.Empty(await db.Reservations.ToListAsync());
    }

    [Fact]
    public async Task UnmappedRoomIsDurableAndAcknowledgedForLocalRetry()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        var booking = Booking() with { Rooms = [Booking().Rooms[0] with { RoomTypeId = "missing" }] };
        await Service(db, http).ReceiveAsync(1, booking, Options(), default);
        var inbox = await db.ChannelBookingRevisions.SingleAsync();
        Assert.NotNull(inbox.ProtectedPayload);
        Assert.NotNull(inbox.AcknowledgedAt);
        Assert.Null(inbox.ProcessedAt);
        Assert.Empty(await db.Reservations.ToListAsync());
        Assert.Contains(await db.ChannelSyncIssues.ToListAsync(), i => i.IssueType == "booking_error" && !i.IsResolved);
    }

    [Fact]
    public async Task OverbookingIsRecordedAndFlagged()
    {
        await using var db = await DatabaseAsync();
        db.Reservations.Add(new Reservation { RoomId = 1, GuestName = "Existing", CheckInDate = new(2026, 10, 1), CheckOutDate = new(2026, 10, 3) });
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        await Service(db, http).ReceiveAsync(1, Booking(), Options(), default);
        Assert.Equal(2, await db.Reservations.CountAsync());
        Assert.True((await db.ChannelBookingRevisions.SingleAsync()).RequiresReview);
        Assert.Contains(await db.ChannelSyncIssues.ToListAsync(), issue => issue.IssueType == "overbooking");
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public async Task InboundChildrenUseSeparateLimitAndKeepProviderPrice(int maxChildren, bool requiresReview)
    {
        await using var db = await DatabaseAsync();
        var room = await db.Rooms.SingleAsync();
        room.MaxChildren = maxChildren;
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        var booking = Booking() with { Rooms = [Booking().Rooms[0] with { Children = 1 }] };
        await Service(db, http).ReceiveAsync(1, booking, Options(), default);
        var reservation = Assert.Single(await db.Reservations.ToListAsync());
        Assert.Equal(2, reservation.GuestCount);
        Assert.Equal(1, reservation.ChildCount);
        Assert.Null(reservation.ChildAges); // Channex revision carries counts, not ages.
        Assert.Equal(230m, reservation.TotalPrice);
        Assert.Equal(requiresReview, (await db.ChannelBookingRevisions.SingleAsync()).RequiresReview);
        Assert.Equal(requiresReview, await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "overbooking"));
    }

    [Fact]
    public async Task InboundBookingAssignsFreePhysicalRoomInAggregatedType()
    {
        await using var db = await DatabaseAsync();
        db.Rooms.Add(new Room { Id = 2, Name = "102", RoomCode = "102", Capacity = 2, BasePrice = 100 });
        var type = await db.ChannelRoomTypes.SingleAsync();
        db.ChannelRoomTypeMembers.Add(new ChannelRoomTypeMember { ChannelRoomTypeId = type.Id, RoomId = 2, IsActive = true });
        db.Reservations.Add(new Reservation { RoomId = 1, GuestName = "Existing", CheckInDate = new(2026, 10, 1), CheckOutDate = new(2026, 10, 3), Status = ReservationStatus.Confirmed });
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        await Service(db, http).ReceiveAsync(1, Booking(), Options(), default);
        var reservation = Assert.Single(await db.Reservations.Where(r => r.ExternalId != null).ToListAsync());
        Assert.Equal(2, reservation.RoomId);   // free room chosen, not the occupied one
        Assert.False((await db.ChannelBookingRevisions.SingleAsync()).RequiresReview);
        Assert.DoesNotContain(await db.ChannelSyncIssues.ToListAsync(), i => i.IssueType == "overbooking");
    }

    [Fact]
    public async Task ModificationPreservesCalendarAndCancellationCancelsAllSegments()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking() with { Rooms = [Booking().Rooms[0], Booking().Rooms[0]] }, Options(), default);
        await service.ReceiveAsync(1, Booking() with { RevisionId = Guid.NewGuid().ToString(), Status = "modified", Amount = 999 }, Options(), default);
        Assert.All(await db.Reservations.ToListAsync(), r => Assert.Equal(230m, r.TotalPrice));
        await service.ReceiveAsync(1, Booking() with { RevisionId = Guid.NewGuid().ToString(), Status = "cancelled", Rooms = [] }, Options(), default);
        Assert.Equal(2, await db.Reservations.CountAsync());
        Assert.All(await db.Reservations.ToListAsync(), r => Assert.Equal(ReservationStatus.Cancelled, r.Status));
    }

    [Fact]
    public async Task ForeignPropertyIsNotAppliedOrAcknowledged()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => throw new Exception("Must not ACK a foreign property")));
        await Service(db, http).ReceiveAsync(1, Booking() with { PropertyId = Guid.NewGuid().ToString() }, Options(), default);
        Assert.Empty(await db.Reservations.ToListAsync());
        Assert.Empty(await db.ChannelBookingRevisions.ToListAsync());
        Assert.Single(await db.ChannelSyncIssues.ToListAsync());
    }

    [Fact]
    public void NormalizedPayloadExcludesCardDataAndRetainsMajorUnitAmount()
    {
        using var json = JsonDocument.Parse("""
        {"id":"revision", "attributes":{"booking_id":"booking", "amount":"230.00", "customer":null,
        "guarantee":{"card_number":"sensitive-card"}, "raw_message":"sensitive-raw", "rooms":null}}
        """);
        var booking = ChannexBookingData.Parse(json.RootElement);
        Assert.Equal(230m, booking.Amount);
        var stored = JsonSerializer.Serialize(booking);
        Assert.DoesNotContain("sensitive", stored);
        Assert.Empty(booking.Rooms);
    }

    [Fact]
    public async Task ContentSyncCreatesOnceAndUsesCleanRoomNameWithoutChangingIds()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = new ContentHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        await service.SyncContentAsync(default);
        await service.SyncContentAsync(default);
        Assert.Equal(2, handler.Creates);
        var type = await db.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
        Assert.Equal("Room 101", type.Title);
        Assert.Equal(RoomTypeId, type.ExternalRoomTypeId);
        Assert.Equal("Room 101", handler.RoomTitle);
        Assert.Single(type.Members);
    }

    [Fact]
    public async Task ContentSyncPreservesCustomGroupedTitleAndExistingRemoteIds()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
        type.Title = "Aile Süiti";
        type.ExternalRatePlanId = NewRateId;
        var second = new Room { Id = 2, Name = "Room 102", RoomCode = "102", Capacity = 2, BasePrice = 100 };
        db.Rooms.Add(second);
        type.Members.Add(new ChannelRoomTypeMember { Room = second, IsActive = true });
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: true, roomCount: 2);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        await service.SyncContentAsync(default);
        second.Name = "Renamed physical room";
        await db.SaveChangesAsync();
        await service.SyncContentAsync(default);

        Assert.Equal("Aile Süiti", type.Title);
        Assert.Equal("Aile Süiti", handler.RoomTitle);
        Assert.Equal(RoomTypeId, type.ExternalRoomTypeId);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
        Assert.Equal(0, handler.RoomCreates);
    }

    [Fact]
    public async Task ContentSyncConvertsLegacyAutomaticTitleOnExistingRemoteId()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: true);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        await service.SyncContentAsync(default);

        Assert.Equal("Room 101", type.Title);
        Assert.Equal("Room 101", handler.RoomTitle);
        Assert.Equal(RoomTypeId, type.ExternalRoomTypeId);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
        Assert.Equal(0, handler.RoomCreates);
    }

    [Fact]
    public async Task ContentSyncCreatesPerPersonPlanWithOneOptionPerAdult()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        var room = await db.Rooms.SingleAsync();
        room.Capacity = 3; room.BaseGuestCount = 2; room.ExtraGuestPrice = 150;   // previously rejected by content sync
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var handler = new ContentHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        await service.SyncContentAsync(default);
        await service.SyncContentAsync(default);

        var create = handler.RatePlanWrites[0];
        Assert.Equal("per_person", create.GetProperty("sell_mode").GetString());
        Assert.Equal("manual", create.GetProperty("rate_mode").GetString());
        var options = create.GetProperty("options").EnumerateArray().ToList();
        Assert.Equal(new[] { 1, 2, 3 }, options.Select(o => o.GetProperty("occupancy").GetInt32()));
        Assert.Equal(new[] { false, true, false }, options.Select(o => o.GetProperty("is_primary").GetBoolean()));
        Assert.All(options, o => Assert.Equal(0, o.GetProperty("rate").GetInt32()));
        Assert.False(handler.RatePlanWrites[1].TryGetProperty("options", out _));   // already in target shape: options untouched
        Assert.Equal(2, handler.Creates);
    }

    [Fact]
    public async Task ContentSyncRejectsLegacyPerRoomBeforeRemoteWrites()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: true, legacyPlan: true);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        Assert.Contains("sell_mode değeri değiştirilemez", error.Message);
        Assert.Equal(0, handler.PlanCreates);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
        Assert.Empty(handler.PlanPuts);
    }

    [Fact]
    public async Task ContentSyncRejectsMoreThanEighteenPersonOptionsBeforeRemoteWrites()
    {
        await using var db = await DatabaseAsync();
        (await db.Rooms.SingleAsync()).Capacity = 19;
        await db.SaveChangesAsync();
        var handler = new ContentHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.Contains("en çok 18 doluluk", error.Message);
        Assert.Equal(0, handler.Creates);
        Assert.Empty(handler.RatePlanWrites);
    }

    [Fact]
    public async Task LegacyPerRoomPlanWithOccupancyPricingWithholdsRatesAndClosesStock()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        var room = await db.Rooms.SingleAsync();
        room.BaseGuestCount = 1; room.ExtraGuestPrice = 40;   // the second adult pays the extra-guest fee
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: true, legacyPlan: true);
        using var http = new HttpClient(handler);
        var options = Options(); options.HorizonDays = 2;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        await service.PlanAsync(await service.ConnectionAsync(default), true, default);

        var closure = Assert.Single(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability).ToListAsync());
        Assert.Equal(ChannelSyncOperation.Availability, closure.Operation);
        Assert.All(JsonDocument.Parse(closure.PayloadJson!).RootElement.GetProperty("Values").EnumerateArray(),
            value => Assert.Equal(0, value.GetProperty("availability").GetInt32()));
        var issue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == "rate_structure" && !i.IsResolved);
        Assert.Equal("rate_structure", issue.IssueType);
        Assert.Equal(NewRateId, issue.ExternalReference);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && i.ExternalReference == RoomTypeId && !i.IsResolved));

        var readbackOptions = Options(); readbackOptions.HorizonDays = 1;
        using (var readbackHttp = new HttpClient(new PerPersonReadbackHandler(readbackOptions.Today, "scalar", "100.00", "per_room", firstAvailability: 0)))
        {
            var readback = new ChannexSyncService(db, new ChannexStagingClient(readbackHttp),
                Microsoft.Extensions.Options.Options.Create(readbackOptions));
            var connection = await readback.ConnectionAsync(default);
            var verdict = await readback.VerifyDetailedAsync(connection, default);
            Assert.Equal(ChannexReadbackStatus.Partial, verdict.Status);
            Assert.Contains("Fiyat doğrulanmadı", verdict.Summary);
            Assert.Contains("yalnız stok doğrulandı", verdict.Summary);
            Assert.Null(await readback.VerifyAsync(connection, default));
            Assert.Equal("partial", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        }

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        Assert.Contains("Yeni per_person planı", error.Message);
        Assert.Empty(handler.PlanPuts);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
    }

    // B5: a per_person read-back is Full only when every occupancy price is seen. A lone scalar (how Channex really reads a
    // per_person plan back) proves the plan's primary-occupancy price only: FullPrimary when it equals it.
    [Theory]
    [InlineData("array", "100.00", ChannexReadbackStatus.Full)]
    [InlineData("array", "90.00", ChannexReadbackStatus.Failed)]
    [InlineData("partial-array", "100.00", ChannexReadbackStatus.Partial)]
    [InlineData("map", "100.00", ChannexReadbackStatus.Full)]
    [InlineData("scalar", "100.00", ChannexReadbackStatus.FullPrimary)]
    [InlineData("scalar", "90.00", ChannexReadbackStatus.Failed)]
    [InlineData("unreadable", "100.00", ChannexReadbackStatus.Failed)]
    public async Task VerifyReadsBackPerPersonRates(string shape, string readRate, ChannexReadbackStatus expected)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, shape, readRate));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);

        var result = await service.VerifyDetailedAsync(connection, default);
        var legacy = await service.VerifyAsync(connection, default);

        Assert.Equal(expected, result.Status);
        var state = await db.ChannexSyncStates.SingleAsync();
        Assert.Equal(expected == ChannexReadbackStatus.FullPrimary ? "full_primary" : expected.ToString().ToLowerInvariant(),
            state.LastReadbackStatus);
        Assert.NotNull(state.LastReadbackAt);
        switch (expected)
        {
            case ChannexReadbackStatus.Full:
                Assert.Null(result.Summary); Assert.Null(legacy); Assert.Null(state.LastReadbackError);
                break;
            case ChannexReadbackStatus.FullPrimary:
                Assert.Null(legacy);
                Assert.Contains("yalnız ana kişi sayısının fiyatını gösteriyor", result.Summary);
                Assert.DoesNotContain("Kısmi doğrulama", result.Summary);
                Assert.Equal(result.Summary, state.LastReadbackError);
                break;
            case ChannexReadbackStatus.Partial:
                Assert.Null(legacy); // not a mismatch, but not recorded as fully verified either
                Assert.Contains("Kısmi doğrulama", result.Summary);
                Assert.Equal(result.Summary, state.LastReadbackError);
                break;
            default:
                Assert.Contains(shape == "unreadable" ? "fiyat geri okunamadı" : "fiyat uyuşmuyor", legacy);
                Assert.Equal(legacy, state.LastReadbackError);
                break;
        }
    }

    [Theory]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    [InlineData(3, true, false)]
    public async Task StayRestrictionReadbackMismatchFailsVerification(int minStay, bool cta, bool ctd)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        var options = Options(); options.HorizonDays = 1;
        db.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = type.Id,
            StartDate = options.Today, EndDate = options.Today, MinStayArrival = 3,
            ClosedToArrival = true, ClosedToDeparture = true });
        await db.SaveChangesAsync();
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00",
            minStayRead: minStay, closedToArrivalRead: cta, closedToDepartureRead: ctd));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);
        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Contains("konaklama kısıtları", result.Summary);
    }

    [Theory]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    public async Task ClearedStayRestrictionDetectsStaleRemoteValue(int minStay, bool cta, bool ctd)
    {
        await using var db = await DatabaseAsync();
        (await db.ChannelRoomTypes.SingleAsync()).ExternalRatePlanId = NewRateId;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 1;
        using var http = new HttpClient(new PerPersonReadbackHandler(options.Today, "array", "100.00",
            minStayRead: minStay, closedToArrivalRead: cta, closedToDepartureRead: ctd));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Failed, result.Status);
        Assert.Contains("konaklama kısıtları", result.Summary);
    }

    [Fact]
    public async Task StayRestrictionReadbackRequestsAllOwnedFields()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = NewRateId;
        var options = Options(); options.HorizonDays = 1;
        db.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = type.Id,
            StartDate = options.Today, EndDate = options.Today, MinStayArrival = 3,
            ClosedToArrival = true, ClosedToDeparture = true });
        await db.SaveChangesAsync();
        var handler = new PerPersonReadbackHandler(options.Today, "array", "100.00",
            minStayRead: 3, closedToArrivalRead: true, closedToDepartureRead: true);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));

        var result = await service.VerifyDetailedAsync(await service.ConnectionAsync(default), default);

        Assert.Equal(ChannexReadbackStatus.Full, result.Status);
        var stayQuery = Assert.Single(handler.RestrictionQueries, query => !query.Contains("filter[restrictions]=rate", StringComparison.Ordinal));
        var filter = Assert.Single(stayQuery.TrimStart('?').Split('&'), part => part.StartsWith("filter[restrictions]=", StringComparison.Ordinal));
        Assert.Equal("min_stay_arrival,closed_to_arrival,closed_to_departure,stop_sell,max_stay", filter["filter[restrictions]=".Length..]);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(10.005)]
    public async Task InvalidExtraGuestPriceIsRejectedBeforeAnyRemoteWrite(decimal extra)
    {
        await using var db = await DatabaseAsync();
        (await db.Rooms.SingleAsync()).ExtraGuestPrice = extra;
        await db.SaveChangesAsync();
        var handler = new ContentHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.Contains("ek kişi ücreti", error.Message);
        Assert.Equal(0, handler.Creates);
        Assert.Empty(handler.RatePlanWrites);
    }

    [Fact]
    public async Task EnsureRoomTypesReusesEmptiedSyncedSingletonAndKeepsRemoteIds()
    {
        await using var db = await DatabaseAsync();
        var original = await db.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
        var originalId = original.Id;
        var remoteRoomId = original.ExternalRoomTypeId;
        var remoteRateId = original.ExternalRatePlanId;
        db.ChannelRoomTypeMembers.RemoveRange(original.Members);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var http = new HttpClient(new Handler(_ => throw new Exception("Ensure must not call Channex")));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var property = await db.ChannelPropertyMappings.SingleAsync();
        await service.EnsureRoomTypesAsync(property, default);

        var reused = await db.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
        Assert.Equal(originalId, reused.Id);
        Assert.Equal(remoteRoomId, reused.ExternalRoomTypeId);
        Assert.Equal(remoteRateId, reused.ExternalRatePlanId);
        Assert.Equal("101", reused.Code);
        Assert.Single(reused.Members);
    }

    [Fact]
    public async Task RepairRecreatesDeletedRoomAndPlanThenQueuesFullPush()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        db.ChannelSyncOutbox.Add(new ChannelSyncOutbox
        {
            ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability,
            IdempotencyKey = "stale", PayloadJson = $"{{\"room_type_id\":\"{RoomTypeId}\"}}"
        });
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: false, planExists: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        var status = await service.InspectContentAsync(propertyId, default);
        Assert.Equal(ChannexContentState.RoomTypeMissing, status[type.Id]);
        var repaired = await service.RepairContentAsync(propertyId, type.Id, default);

        Assert.True(repaired.Changed);
        Assert.Equal(ChannexContentState.RoomTypeMissing, repaired.PreviousState);
        Assert.Equal(1, handler.RoomCreates);
        Assert.Equal(1, handler.PlanCreates);
        db.ChangeTracker.Clear();
        var saved = await db.ChannelRoomTypes.SingleAsync();
        Assert.Equal(NewRoomTypeId, saved.ExternalRoomTypeId);
        Assert.Equal(NewRateId, saved.ExternalRatePlanId);
        Assert.Equal(ChannelSyncStatus.Completed, (await db.ChannelSyncOutbox.SingleAsync(j => j.IdempotencyKey == "stale")).Status);
        Assert.Equal(2, await db.ChannelSyncOutbox.CountAsync(j => j.IdempotencyKey != "stale" && j.AggregateType != "ari_change"));
    }

    [Fact]
    public async Task RepairMissingPlanPreservesHealthyRoomAndIsIdempotent()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        Assert.Equal(ChannexContentState.RatePlanMissing,
            (await service.InspectContentAsync(propertyId, default))[type.Id]);
        var repaired = await service.RepairContentAsync(propertyId, type.Id, default);
        var repeated = await service.RepairContentAsync(propertyId, type.Id, default);

        Assert.True(repaired.Changed);
        Assert.False(repeated.Changed);
        Assert.Equal(0, handler.RoomCreates);
        Assert.Equal(1, handler.PlanCreates);
        Assert.Equal(RoomTypeId, type.ExternalRoomTypeId);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
    }

    [Fact]
    public async Task InventoryApiFailureDoesNotBecomeDeletionOrChangeMappings()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: false, planExists: false) { FailInventory = true };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        await Assert.ThrowsAnyAsync<ChannexStagingException>(() => service.InspectContentAsync(propertyId, default));
        await Assert.ThrowsAnyAsync<ChannexStagingException>(() => service.RepairContentAsync(propertyId, type.Id, default));

        Assert.Equal(RoomTypeId, type.ExternalRoomTypeId);
        Assert.Equal(OldRateId, type.ExternalRatePlanId);
        Assert.Equal(0, handler.RoomCreates);
        Assert.Equal(0, handler.PlanCreates);
    }

    [Fact]
    public async Task RepairLostCreateResponseReconcilesWithoutDuplicatePost()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: false, planExists: false) { LoseFirstRoomCreateResponse = true };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        var repaired = await service.RepairContentAsync(propertyId, type.Id, default);
        var repeated = await service.RepairContentAsync(propertyId, type.Id, default);

        Assert.True(repaired.Changed);
        Assert.False(repeated.Changed);
        Assert.Equal(1, handler.RoomCreates);
        Assert.Equal(1, handler.PlanCreates);
        Assert.Equal(NewRoomTypeId, type.ExternalRoomTypeId);
    }

    [Fact]
    public async Task UncertainCreatePersistsPendingStateAndRetryNeverPostsDuplicate()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: false, planExists: false)
        {
            LoseFirstRoomCreateResponse = true,
            FailInventoryAfterRoomCreate = true
        };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.RepairContentAsync(propertyId, type.Id, default));
        Assert.Contains("sonucu belirsiz", error.Message);
        Assert.True(type.RoomTypeCreatePending);
        Assert.Equal(1, handler.RoomCreates);

        handler.FailInventoryAfterRoomCreate = false;
        var repaired = await service.RepairContentAsync(propertyId, type.Id, default);

        Assert.True(repaired.Changed);
        Assert.Equal(1, handler.RoomCreates);
        Assert.Equal(NewRoomTypeId, type.ExternalRoomTypeId);
        Assert.False(type.RoomTypeCreatePending);
    }

    [Fact]
    public async Task PendingReconciliationDistinguishesSameNamedTypesByClaimedRemoteId()
    {
        await using var db = await DatabaseAsync();
        var property = await db.ChannelPropertyMappings.SingleAsync();
        var target = await db.ChannelRoomTypes.SingleAsync();
        target.Title = "Standart Oda";
        target.ExternalRoomTypeId = null;
        target.ExternalRatePlanId = null;
        target.RoomTypeCreatePending = true;
        // Durable evidence: the claimed RoomTypeId pre-existed (in baseline); NewRoomTypeId appeared after our POST.
        target.RoomTypeCreateBaselineJson = JsonSerializer.Serialize(new[] { RoomTypeId });
        target.RoomTypeCreateSignature = string.Join('', "Standart Oda", "1", "2");
        db.ChannelRoomTypes.Add(new ChannelRoomType
        {
            ChannelPropertyMappingId = property.Id, Code = "claimed", Title = "Standart Oda",
            ExternalRoomTypeId = RoomTypeId, ExternalRatePlanId = OldRateId, IsActive = false
        });
        await db.SaveChangesAsync();
        var handler = new SameNameReconciliationHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        var repaired = await service.RepairContentAsync(property.Id, target.Id, default);

        Assert.True(repaired.Changed);
        Assert.Equal(NewRoomTypeId, target.ExternalRoomTypeId);
        Assert.Equal(0, handler.RoomCreates);
        Assert.Equal(1, handler.PlanCreates);
    }

    [Fact]
    public async Task RemoteServerErrorOnCreateIsAmbiguousAndNeverRePosts()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        // The record IS created server-side, then the server returns 500 — proving nothing about rejection.
        var handler = new RepairHandler(roomExists: false, planExists: false) { RoomCreateHttpError = 500 };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        var repaired = await service.RepairContentAsync(propertyId, type.Id, default);
        var repeated = await service.RepairContentAsync(propertyId, type.Id, default);

        Assert.True(repaired.Changed);
        Assert.False(repeated.Changed);
        Assert.Equal(1, handler.RoomCreates);          // 500 after create → reconciled, never a second POST
        Assert.Equal(NewRoomTypeId, type.ExternalRoomTypeId);
    }

    [Fact]
    public async Task PreExistingRemoteRecordInBaselineIsNotAdopted()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRoomTypeId = null;
        type.ExternalRatePlanId = null;
        type.RoomTypeCreatePending = true;
        // The only same-named remote record already existed before our POST (it is in the baseline).
        type.RoomTypeCreateBaselineJson = JsonSerializer.Serialize(new[] { RoomTypeId });
        type.RoomTypeCreateSignature = string.Join('', "Room 101", "1", "2");
        await db.SaveChangesAsync();
        var handler = new RepairHandler(roomExists: true, planExists: false);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var propertyId = (await db.ChannelPropertyMappings.SingleAsync()).Id;

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.RepairContentAsync(propertyId, type.Id, default));

        Assert.Contains("uzlaştırılamadı", error.Message);
        Assert.Equal(0, handler.RoomCreates);          // never posts a duplicate
        db.ChangeTracker.Clear();
        var reloaded = await db.ChannelRoomTypes.SingleAsync();
        Assert.Null(reloaded.ExternalRoomTypeId);      // pre-existing record was NOT wrongly adopted
        Assert.True(reloaded.RoomTypeCreatePending);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TimeoutThenFailedReadbackPersistsPendingAndReconcilesInANewDbContext()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var handler = new RepairHandler(roomExists: false, planExists: false)
        {
            TimeoutFirstRoomCreate = true,           // the POST times out AFTER the record is created
            FailInventoryAfterRoomCreate = true      // and the immediate read-back also fails
        };
        using var http = new HttpClient(handler);
        await using var setup = new ApplicationDbContext(options);
        try
        {
            await setup.Database.MigrateAsync();
            await using (var seed = PgDb(options))
            {
                seed.Tenants.Add(new Tenant { Id = IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.TenantId,
                    Slug = "compat", Name = "Compat", IsActive = true });
                var room = new Room { Name = "Room 101", RoomCode = "101", Capacity = 2, BaseGuestCount = 2, BasePrice = 100, IsActive = true };
                seed.ChannelConnections.Add(new ChannelConnection
                {
                    ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                    Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test",
                        RoomTypes = [new ChannelRoomType { Code = "101", Title = "101 - Room 101", ExternalRoomTypeId = RoomTypeId, ExternalRatePlanId = OldRateId,
                            RatePlanDisplayName = "IVA STANDARD 101", Members = [new ChannelRoomTypeMember { Room = room, IsActive = true }] }] }]
                });
                await seed.SaveChangesAsync();
            }
            int propertyId, typeId;
            await using (var ctx1 = PgDb(options))
            {
                var service1 = new ChannexSyncService(ctx1, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
                propertyId = (await ctx1.ChannelPropertyMappings.SingleAsync()).Id;
                typeId = (await ctx1.ChannelRoomTypes.SingleAsync()).Id;
                var err = await Assert.ThrowsAsync<ChannexStagingException>(() => service1.RepairContentAsync(propertyId, typeId, default));
                Assert.Contains("belirsiz", err.Message);
            }
            Assert.Equal(1, handler.RoomCreates);

            // Restart: a brand-new DbContext must reconcile from the DURABLE evidence, with no second POST.
            handler.FailInventoryAfterRoomCreate = false;
            await using (var ctx2 = PgDb(options))
            {
                var service2 = new ChannexSyncService(ctx2, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
                var repaired = await service2.RepairContentAsync(propertyId, typeId, default);
                Assert.True(repaired.Changed);
            }
            Assert.Equal(1, handler.RoomCreates);

            await using var verify = PgDb(options);
            var saved = await verify.ChannelRoomTypes.SingleAsync();
            Assert.Equal(NewRoomTypeId, saved.ExternalRoomTypeId);
            Assert.False(saved.RoomTypeCreatePending);
            Assert.Null(saved.RoomTypeCreateBaselineJson);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext PgDb(DbContextOptions<ApplicationDbContext> options) =>
        new(options, IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext());

    [Fact]
    public async Task RepairCannotAddressRoomTypeFromAnotherTenant()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var tenantA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        await using (var platform = new ApplicationDbContext(options))
        {
            platform.Tenants.AddRange(
                new Tenant { Id = tenantA, Slug = "a", Name = "A", IsActive = true },
                new Tenant { Id = tenantB, Slug = "b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();
        }
        int propertyId;
        int typeId;
        await using (var dbA = new ApplicationDbContext(options, new RepairTenantContext(tenantA)))
        {
            var room = new Room { Name = "101", RoomCode = "101", Capacity = 2, BasePrice = 100 };
            var type = new ChannelRoomType
            {
                Code = "101", Title = "101 - 101", ExternalRoomTypeId = RoomTypeId,
                ExternalRatePlanId = OldRateId, Members = [new ChannelRoomTypeMember { Room = room, IsActive = true }]
            };
            var property = new ChannelPropertyMapping
            {
                ExternalPropertyId = PropertyId, PropertyName = "A", RoomTypes = [type]
            };
            dbA.ChannelConnections.Add(new ChannelConnection
            {
                ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "A",
                ApiBaseUrl = ChannexStagingClient.BaseUrl, Properties = [property]
            });
            await dbA.SaveChangesAsync();
            propertyId = property.Id;
            typeId = type.Id;
        }
        var requests = 0;
        using var http = new HttpClient(new Handler(_ => { requests++; throw new Exception("must not call remote"); }));
        await using var dbB = new ApplicationDbContext(options, new RepairTenantContext(tenantB));
        var service = new ChannexSyncService(dbB, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));

        await Assert.ThrowsAsync<ChannexStagingException>(() => service.RepairContentAsync(propertyId, typeId, default));
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task DeltaSnapshotSurvivesTrackerResetAndQueuesOnlyNewChanges()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        using var http = new HttpClient(new ContentHandler());
        var options = Options(); options.HorizonDays = 2;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SyncContentAsync(default);
        await service.PlanAsync(await service.ConnectionAsync(default), false, default);
        Assert.Equal(2, await db.ChannelSyncOutbox.CountAsync(j => j.AggregateType != "ari_change"));
        db.ChangeTracker.Clear();
        await service.PlanAsync(await service.ConnectionAsync(default), false, default);
        Assert.Equal(2, await db.ChannelSyncOutbox.CountAsync(j => j.AggregateType != "ari_change"));
        (await db.Rooms.SingleAsync()).BasePrice = 125;
        await db.SaveChangesAsync();
        await service.PlanAsync(await service.ConnectionAsync(default), false, default);
        Assert.Equal(3, await db.ChannelSyncOutbox.CountAsync(j => j.AggregateType != "ari_change"));
        Assert.Equal(ChannelSyncOperation.RatesAndRestrictions, (await db.ChannelSyncOutbox.OrderByDescending(j => j.Id).FirstAsync()).Operation);
    }

    [Fact]
    public async Task EmptiedSyncedTypePushesZeroAvailabilityToCloseItOut()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        using var http = new HttpClient(new ContentHandler());
        var options = Options(); options.HorizonDays = 2;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SyncContentAsync(default);   // creates a size-1 synced type for room 1
        // Empty the synced type: deactivate the room and drop its membership.
        (await db.Rooms.SingleAsync()).IsActive = false;
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var snapshot = await service.SnapshotAsync(await service.ConnectionAsync(default), default);
        Assert.NotEmpty(snapshot);
        Assert.All(snapshot, d => Assert.Equal(0, d.Availability));  // closed out on the OTA side
        Assert.All(snapshot, d => Assert.Null(d.Rate));
    }

    // Prova rehearsal: one of four room types mapped. An unmapped type or an unassigned room used to stop the whole
    // plan, so the mapped type's stock never reached the OTA (overbooking risk). Now they are skipped and reported.
    [Fact]
    public async Task UnmappedTypeAndUnassignedRoomDoNotStopTheMappedStock()
    {
        await using var db = await DatabaseAsync();
        const string activeRateId = "66666666-6666-6666-6666-666666666666";
        var property = await db.ChannelPropertyMappings.SingleAsync();
        var activeType = await db.ChannelRoomTypes.SingleAsync();
        activeType.ExternalRatePlanId = activeRateId;
        db.Rooms.Add(new Room { Id = 2, Name = "Room 201", RoomCode = "201", Capacity = 2, BasePrice = 100 });
        db.Rooms.Add(new Room { Id = 3, Name = "Room 301", RoomCode = "301", Capacity = 2, BasePrice = 100 });
        db.ChannelRoomTypes.Add(new ChannelRoomType
        {
            ChannelPropertyMappingId = property.Id, Code = "201", Title = "Eşleşmemiş Suit", IsActive = true,
            Members = [new ChannelRoomTypeMember { RoomId = 2, IsActive = true }]
        });
        await db.SaveChangesAsync();

        var options = Options(); options.HorizonDays = 2;
        using var http = new HttpClient(new StockOnlyHandler(options.Today, "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888", activeRateId));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);

        var availability = await db.ChannelSyncOutbox.SingleAsync(j => j.Operation == ChannelSyncOperation.Availability);
        Assert.Contains(RoomTypeId, availability.PayloadJson);
        var issues = await db.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync();
        var unmapped = Assert.Single(issues, i => i.IssueType == ChannexSyncService.UnmappedTypeIssue);
        Assert.Equal(("Eşleşmemiş Suit", ChannelSyncIssueSeverity.Warning), (unmapped.ExternalReference, unmapped.Severity));
        Assert.Equal("301", Assert.Single(issues, i => i.IssueType == ChannexSyncService.UnassignedRoomIssue).ExternalReference);

        // Mapping the room clears its warning on the next plan; the other warning stays open.
        db.ChannelRoomTypes.Single(t => t.Code == "201").Members.Add(new ChannelRoomTypeMember { RoomId = 3, IsActive = true });
        await db.SaveChangesAsync();
        await service.PlanAsync(connection, false, default);
        Assert.Equal([ChannexSyncService.UnmappedTypeIssue],
            await db.ChannelSyncIssues.Where(i => !i.IsResolved).Select(i => i.IssueType).ToListAsync());
    }

    [Fact]
    public async Task NoMappedTypeIsStillAClearError()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRoomTypeId = null;
        type.ExternalRatePlanId = null;
        await db.SaveChangesAsync();
        var options = Options(); options.HorizonDays = 2;
        using var http = new HttpClient(new StockOnlyHandler(options.Today, "77777777-7777-7777-7777-777777777777",
            "88888888-8888-8888-8888-888888888888", "66666666-6666-6666-6666-666666666666"));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var error = await Assert.ThrowsAsync<ChannexStagingException>(async () => await service.PlanAsync(await service.ConnectionAsync(default), true, default));
        Assert.Contains("Hiçbir oda tipi Channex ile eşleştirilmemiş", error.Message);
    }

    [Fact]
    public async Task EmptySyncedTypeFlowsThroughPlanSendAndDoctorAsStockOnly()
    {
        await using var db = await DatabaseAsync();
        const string emptyRoomId = "77777777-7777-7777-7777-777777777777";
        const string emptyRateId = "88888888-8888-8888-8888-888888888888";
        const string activeRateId = "66666666-6666-6666-6666-666666666666";
        var property = await db.ChannelPropertyMappings.SingleAsync();
        var activeType = await db.ChannelRoomTypes.SingleAsync();
        activeType.ExternalRatePlanId = activeRateId;
        activeType.RatePlanDisplayName = "IVA STANDARD 101";
        db.ChannelRoomTypes.Add(new ChannelRoomType
        {
            ChannelPropertyMappingId = property.Id, Code = "old-101", Title = "Eski 101", IsActive = true,
            ExternalRoomTypeId = emptyRoomId, ExternalRatePlanId = emptyRateId, RatePlanDisplayName = "IVA STANDARD old-101"
        });
        await db.SaveChangesAsync();

        var options = Options(); options.HorizonDays = 2;
        var handler = new StockOnlyHandler(options.Today, emptyRoomId, emptyRateId, activeRateId);
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);

        Assert.DoesNotContain(await db.ChannelSyncIssues.ToListAsync(), i => i.IssueType == "rate_validation" && i.ExternalReference == emptyRateId);
        var jobs = await db.ChannelSyncOutbox.Where(j => j.AggregateType != "ari_change").OrderBy(j => j.Id).ToListAsync();
        Assert.Equal(2, jobs.Count);
        Assert.Single(jobs.Where(j => j.Operation == ChannelSyncOperation.RatesAndRestrictions));
        foreach (var job in jobs) job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        await service.SendPendingAsync(connection, default);
        Assert.Contains("availability", handler.PostedEndpoints);
        Assert.Contains("restrictions", handler.PostedEndpoints);
        Assert.DoesNotContain(handler.PostedRates, id => id == emptyRateId);

        var state = await service.StateAsync(connection.Id, default);
        state.LastFeedPollAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        // Runtime diagnostics now require a real activated tenant and persisted connection snapshot.
        var doctorTenant = await db.Tenants.SingleAsync(t => t.Id == db.CurrentTenantId);
        doctorTenant.AllowedModulesJson = "[\"channel_channex\"]";
        doctorTenant.ChannexWebhookEnabled = true;
        doctorTenant.ChannexWebhookPropertyId = options.PropertyId;
        var store = new IVA.HotelManagement.Web.Services.TenantIntegrationStore(db, new EphemeralDataProtectionProvider());
        await store.SaveChannexPlatformSettingsAsync(options);
        var guard = new IVA.HotelManagement.Web.Services.ChannexRuntimeGuard(db, store,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext());
        var runtime = new ChannexRuntime(db, service, Service(db, http), new ChannexStagingClient(http), guard);
        Assert.Empty(await runtime.DoctorAsync(default));
    }

    [Fact]
    public async Task AckFailureIsRetryableWithoutReapplyingBooking()
    {
        await using var db = await DatabaseAsync();
        var fail = true;
        using var http = new HttpClient(new Handler(_ => fail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") } : Ok()));
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.Null((await db.ChannelBookingRevisions.SingleAsync()).AcknowledgedAt);
        fail = false;
        await service.ReceiveAsync(1, Booking(), Options(), default);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.NotNull((await db.ChannelBookingRevisions.SingleAsync()).AcknowledgedAt);
    }

    [Fact]
    public async Task CancelBeforeNewPreventsResurrection()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking() with { Status = "cancelled" }, Options(), default);
        await service.ReceiveAsync(1, Booking() with { RevisionId = Guid.NewGuid().ToString() }, Options(), default);
        Assert.Empty(await db.Reservations.ToListAsync());
    }

    [Fact]
    public void InvalidPriceStillAllowsAvailabilityDelta()
    {
        var batch = Assert.Single(ChannexAri.Delta([Day(availability: 0, rate: 0)], [Day()], Today, false));
        Assert.Equal("availability", batch.Endpoint);
    }

    [Fact]
    public async Task InvalidSecondSegmentDoesNotPersistFirstSegment()
    {
        await using var db = await DatabaseAsync();
        using var http = new HttpClient(new Handler(_ => Ok()));
        await Service(db, http).ReceiveAsync(1, Booking() with
        { Rooms = [Booking().Rooms[0], Booking().Rooms[0] with { RoomTypeId = "missing" }] }, Options(), default);
        Assert.Empty(await db.Reservations.ToListAsync());
        Assert.Null((await db.ChannelBookingRevisions.SingleAsync()).ProcessedAt);
        Assert.NotNull((await db.ChannelBookingRevisions.SingleAsync()).AcknowledgedAt);
    }

    [Fact]
    public async Task PriceBackoffDoesNotBlockStocksButPreservesPriceOrder()
    {
        await using var db = await DatabaseAsync();
        var options = Options();
        var batches = ChannexAri.Delta([Day() with { Date = options.Today }], [], options.Today, true);
        var price = batches.Single(b => b.Endpoint == "restrictions");
        db.ChannelSyncOutbox.AddRange(
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.RatesAndRestrictions, AvailableAt = DateTime.UtcNow.AddHours(1), PayloadJson = JsonSerializer.Serialize(price) },
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.RatesAndRestrictions, PayloadJson = JsonSerializer.Serialize(price) },
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability, PayloadJson = JsonSerializer.Serialize(batches.Single(b => b.Endpoint == "availability")) });
        await db.SaveChangesAsync();
        var sent = 0;
        using var http = new HttpClient(new Handler(request => { Assert.EndsWith("/availability", request.RequestUri!.AbsolutePath); sent++; return Ok(); }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SendPendingAsync(await db.ChannelConnections.SingleAsync(), default);
        Assert.Equal(1, sent);
        Assert.Equal(2, await db.ChannelSyncOutbox.CountAsync(j => j.Status != ChannelSyncStatus.Completed));
    }

    [Fact]
    public async Task PendingRestrictionMustSendBeforeItsResetWhileStockCanPass()
    {
        await using var db = await DatabaseAsync();
        var options = Options();
        var date = options.Today;
        var oldRestriction = ChannexAri.Delta([Day() with { Date = date, MinStayArrival = 3 }],
            [Day() with { Date = date }], date, false).Single(b => b.Endpoint == "restrictions");
        var reset = ChannexAri.Delta([Day() with { Date = date }],
            [Day() with { Date = date, MinStayArrival = 3 }], date, false).Single(b => b.Endpoint == "restrictions");
        var stock = ChannexAri.Delta([Day(availability: 0) with { Date = date }],
            [Day() with { Date = date }], date, false).Single(b => b.Endpoint == "availability");
        db.ChannelSyncOutbox.AddRange(
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.RatesAndRestrictions,
                AvailableAt = DateTime.UtcNow.AddHours(1), PayloadJson = JsonSerializer.Serialize(oldRestriction) },
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.RatesAndRestrictions,
                AvailableAt = DateTime.UtcNow.AddSeconds(-1), PayloadJson = JsonSerializer.Serialize(reset) },
            new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability,
                AvailableAt = DateTime.UtcNow.AddSeconds(-1), PayloadJson = JsonSerializer.Serialize(stock) });
        await db.SaveChangesAsync();
        var sent = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.EndsWith("/availability", request.RequestUri!.AbsolutePath);
            sent++;
            return Ok();
        }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SendPendingAsync(await db.ChannelConnections.SingleAsync(), default);
        Assert.Equal(1, sent);
        Assert.Equal(2, await db.ChannelSyncOutbox.CountAsync(j => j.Operation == ChannelSyncOperation.RatesAndRestrictions
            && j.Status != ChannelSyncStatus.Completed));
    }

    // Channex applies PUT as a partial update: omitted attributes (e.g. rate plan options) keep their stored value.
    private static JsonElement Merge(JsonElement? current, JsonElement update)
    {
        var merged = current is { } existing ? JsonNode.Parse(existing.GetRawText())!.AsObject() : new JsonObject();
        foreach (var property in update.EnumerateObject()) merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        return JsonSerializer.SerializeToElement(merged);
    }

    private sealed class ContentHandler : HttpMessageHandler
    {
        private const string RateId = "66666666-6666-6666-6666-666666666666";
        private JsonElement? room;
        private JsonElement? rate;
        public int Creates { get; private set; }
        public List<JsonElement> RatePlanWrites { get; } = [];
        public string? RoomTitle => room?.GetProperty("title").GetString();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get)
            {
                if (path == "properties/options") return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
                if (path == "room_types") return Json(new { data = room == null ? Array.Empty<object>() : new object[] { new { id = RoomTypeId, attributes = room.Value, relationships = new { property = new { data = new { id = PropertyId } } } } }, meta = new { total = room == null ? 0 : 1 } });
                if (path == "rate_plans") return Json(new { data = rate == null ? Array.Empty<object>() : new object[] { new { id = RateId, attributes = rate.Value, relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = RoomTypeId } } } } }, meta = new { total = rate == null ? 0 : 1 } });
            }
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (path.StartsWith("properties")) return Json(new { data = new { id = PropertyId } });
            if (request.Method == HttpMethod.Post) Creates++;
            if (path.StartsWith("room_types")) { room = body.RootElement.GetProperty("room_type").Clone(); return Json(new { data = new { id = RoomTypeId } }); }
            if (path.StartsWith("rate_plans"))
            {
                var written = body.RootElement.GetProperty("rate_plan").Clone();
                RatePlanWrites.Add(written);
                rate = request.Method == HttpMethod.Put ? Merge(rate, written) : written;
                return Json(new { data = new { id = RateId } });
            }
            throw new Exception("Unexpected endpoint");
        }
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }

    private sealed class RepairHandler(bool roomExists, bool planExists, int roomCount = 1, bool legacyPlan = false) : HttpMessageHandler
    {
        private bool roomExists = roomExists;
        private bool planExists = planExists;
        private string currentRoomId = roomExists ? RoomTypeId : NewRoomTypeId;
        private string currentRoomTitle = "Room 101";
        public bool FailInventory { get; set; }
        public bool FailInventoryAfterRoomCreate { get; set; }
        public bool LoseFirstRoomCreateResponse { get; set; }
        public bool TimeoutFirstRoomCreate { get; set; }   // server may have applied it: ambiguous, keep pending
        public int? RoomCreateHttpError { get; set; }       // e.g. 500/504 returned AFTER the record is created
        public int RoomCreates { get; private set; }
        public int PlanCreates { get; private set; }
        public List<JsonElement> PlanPuts { get; } = [];
        public string RoomTitle => currentRoomTitle;
        public const string LegacyOptionId = "99999999-9999-4999-8999-999999999999";
        private JsonElement planAttributes = JsonSerializer.SerializeToElement(legacyPlan ? (object)new
        {
            title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_room", rate_mode = "manual",
            options = new[] { new { id = LegacyOptionId, occupancy = 2, is_primary = true, rate = "0.00" } }
        } : new
        {
            title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_person", rate_mode = "manual",
            options = new[] { new { id = "opt-1", occupancy = 1, is_primary = false, rate = "0.00" },
                new { id = LegacyOptionId, occupancy = 2, is_primary = true, rate = "0.00" } }
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get)
            {
                if (path == "properties/options")
                    return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
                if ((FailInventory || FailInventoryAfterRoomCreate && RoomCreates > 0) && path is "room_types" or "rate_plans")
                    return Json(new { errors = new { code = "temporary_error" } }, HttpStatusCode.ServiceUnavailable);
                if (path == "room_types")
                    return Json(new
                    {
                        data = roomExists ? new object[] { Room(currentRoomId) } : [],
                        meta = new { total = roomExists ? 1 : 0 }
                    });
                if (path == "rate_plans")
                    return Json(new
                    {
                        data = planExists ? new object[] { Rate(NewRateId, currentRoomId) } : [],
                        meta = new { total = planExists ? 1 : 0 }
                    });
            }
            if (request.Method == HttpMethod.Post && path == "room_types")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                currentRoomTitle = body.RootElement.GetProperty("room_type").GetProperty("title").GetString()!;
                Assert.Equal("Room 101", currentRoomTitle);
                RoomCreates++;
                roomExists = true;
                currentRoomId = NewRoomTypeId;
                if (LoseFirstRoomCreateResponse)
                {
                    LoseFirstRoomCreateResponse = false;
                    throw new HttpRequestException("response lost after accepted create");
                }
                if (TimeoutFirstRoomCreate)
                {
                    TimeoutFirstRoomCreate = false;
                    throw new TaskCanceledException("request timed out after accepted create");
                }
                if (RoomCreateHttpError is int status)
                {
                    RoomCreateHttpError = null; // the record was created above; the server then returned an error
                    return Json(new { errors = new { code = "server_error" } }, (HttpStatusCode)status);
                }
                return Json(new { data = new { id = currentRoomId } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("room_types/"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                currentRoomTitle = body.RootElement.GetProperty("room_type").GetProperty("title").GetString()!;
                return Json(new { data = new { id = currentRoomId } });
            }
            if (request.Method == HttpMethod.Post && path == "rate_plans")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal(currentRoomId, body.RootElement.GetProperty("rate_plan").GetProperty("room_type_id").GetString());
                PlanCreates++;
                planExists = true;
                planAttributes = body.RootElement.GetProperty("rate_plan").Clone();
                return Json(new { data = new { id = NewRateId } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("properties/"))
                return Json(new { data = new { id = PropertyId } });
            if (request.Method == HttpMethod.Put && path.StartsWith("rate_plans/"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var written = body.RootElement.GetProperty("rate_plan").Clone();
                PlanPuts.Add(written);
                planAttributes = Merge(planAttributes, written);
                return Json(new { data = new { id = NewRateId } });
            }
            throw new InvalidOperationException($"Unexpected endpoint: {request.Method} {path}");
        }

        private object Room(string id) => new
        {
            id,
            attributes = new { title = currentRoomTitle, count_of_rooms = roomCount, occ_adults = 2, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };

        private object Rate(string id, string roomId) => new
        {
            id,
            attributes = planAttributes,
            relationships = new
            {
                property = new { data = new { id = PropertyId } },
                room_type = new { data = new { id = roomId } }
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }

    private sealed class StockOnlyHandler(DateOnly today, string emptyRoomId, string emptyRateId, string activeRateId) : HttpMessageHandler
    {
        public List<string> PostedEndpoints { get; } = [];
        public List<string> PostedRates { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Post)
            {
                PostedEndpoints.Add(path);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                if (path == "restrictions")
                    PostedRates.AddRange(body.RootElement.GetProperty("values").EnumerateArray().Select(v => v.GetProperty("rate_plan_id").GetString()!));
                return Json(new { data = new { } });
            }
            if (path == "properties/options")
                return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
            if (path == "room_types")
                return Json(new { data = new object[]
                {
                    Room(RoomTypeId, "IVA 101 | 101 - 101", 1), Room(emptyRoomId, "IVA old-101 | Eski 101", 1)
                }, meta = new { total = 2 } });
            if (path == "rate_plans")
                return Json(new { data = new object[]
                {
                    Rate(activeRateId, RoomTypeId, "IVA STANDARD 101"), Rate(emptyRateId, emptyRoomId, "IVA STANDARD old-101")
                }, meta = new { total = 2 } });
            if (path == "availability")
                return Json(new { data = new Dictionary<string, object>
                {
                    [RoomTypeId] = Days(1), [emptyRoomId] = Days(0)
                } });
            if (path == "restrictions")
                return Json(new { data = new Dictionary<string, object> { [activeRateId] = Days(100, true) } });
            if (path == "booking_revisions/feed") return Json(new { data = Array.Empty<object>(), meta = new { total = 0 } });
            throw new Exception("Unexpected endpoint: " + path);
        }

        private Dictionary<string, object> Days(int value, bool rate = false) => Enumerable.Range(0, 2).ToDictionary(
            i => today.AddDays(i).ToString("yyyy-MM-dd"), i => rate ? (object)new { rate = value } : value);
        private static object Room(string id, string title, int count) => new
        {
            id, attributes = new { title, count_of_rooms = count, occ_adults = 2, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };
        private static object Rate(string id, string roomId, string title) => new
        {
            id, attributes = new { title, currency = "TRY", sell_mode = "per_room", rate_mode = "manual" },
            relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = roomId } } }
        };
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }

    // A per_person plan (1-2 adults, 2 primary) whose restriction read-back is either the documented scalar `rate` or a
    // per-occupancy `rates` array, so Verify is exercised for both shapes.
    private sealed class PerPersonReadbackHandler(DateOnly today, string shape, string readRate,
        string sellMode = "per_person", string? secondRoomTypeId = null, string? secondPlanId = null,
        int secondRoomCount = 0, int firstAvailability = 1, int minStayRead = 1,
        bool closedToArrivalRead = false, bool closedToDepartureRead = false, bool stopSellRead = false, int? maxStayRead = 0,
        int primaryOccupancy = 2) : HttpMessageHandler
    {
        public List<string> RestrictionQueries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (path == "restrictions")
                RestrictionQueries.Add(Uri.UnescapeDataString(request.RequestUri.Query));
            var date = today.ToString("yyyy-MM-dd");
            var rooms = new List<object> { RoomReadback(RoomTypeId, 1) };
            var plans = new List<object> { PlanReadback(NewRateId, RoomTypeId, sellMode) };
            var availability = new Dictionary<string, object>
            {
                [RoomTypeId] = new Dictionary<string, int> { [date] = firstAvailability }
            };
            if (secondRoomTypeId != null && secondPlanId != null)
            {
                rooms.Add(RoomReadback(secondRoomTypeId, secondRoomCount));
                plans.Add(PlanReadback(secondPlanId, secondRoomTypeId, "per_room"));
                availability[secondRoomTypeId] = new Dictionary<string, int> { [date] = secondRoomCount };
            }
            object response = path switch
            {
                "properties/options" => new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } },
                "room_types" => new { data = rooms, meta = new { total = rooms.Count } },
                "rate_plans" => new { data = plans, meta = new { total = plans.Count } },
                "availability" => new { data = availability },
                "restrictions" => new { data = RestrictionReadbacks(date) },
                "booking_revisions/feed" => new { data = Array.Empty<object>(), meta = new { total = 0 } },
                _ => throw new InvalidOperationException("Unexpected endpoint: " + path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response)) });
        }

        private Dictionary<string, object> RestrictionReadbacks(string date)
        {
            var primary = shape switch
            {
                "array" => (object)new { rates = new[] { new { occupancy = 1, rate = readRate }, new { occupancy = 2, rate = readRate } },
                    min_stay_arrival = minStayRead, closed_to_arrival = closedToArrivalRead, closed_to_departure = closedToDepartureRead },
                "partial-array" => (object)new { rates = new[] { new { occupancy = 2, rate = readRate } },
                    min_stay_arrival = minStayRead, closed_to_arrival = closedToArrivalRead, closed_to_departure = closedToDepartureRead },
                "map" => new { rates = new Dictionary<string, string> { ["1"] = readRate, ["2"] = readRate },
                    min_stay_arrival = minStayRead, closed_to_arrival = closedToArrivalRead, closed_to_departure = closedToDepartureRead },
                "scalar" => new { rate = readRate,
                    min_stay_arrival = minStayRead, closed_to_arrival = closedToArrivalRead, closed_to_departure = closedToDepartureRead },
                "unreadable" => new { rate = "n/a",
                    min_stay_arrival = minStayRead, closed_to_arrival = closedToArrivalRead, closed_to_departure = closedToDepartureRead },
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            };
            // Satış durdurma ve en çok gece her biçimde aynı yanıtta gelir (max_stay null = sınır yok).
            var node = JsonSerializer.SerializeToNode(primary)!.AsObject();
            node["stop_sell"] = stopSellRead; node["max_stay"] = maxStayRead;
            var data = new Dictionary<string, object> { [NewRateId] = new Dictionary<string, object> { [date] = node } };
            if (secondPlanId != null)
                data[secondPlanId] = new Dictionary<string, object> { [date] = new
                {
                    rate = 100, min_stay_arrival = 1, closed_to_arrival = false, closed_to_departure = false, stop_sell = false, max_stay = 0
                } };
            return data;
        }

        private static object RoomReadback(string id, int count) => new
        {
            id, attributes = new { title = "Room 101", count_of_rooms = count, occ_adults = 2, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };

        private object PlanReadback(string id, string roomTypeId, string mode) => new
        {
            id, attributes = new { title = "IVA STANDARD 101", currency = "TRY", sell_mode = mode, rate_mode = "manual",
                options = new[] { new { occupancy = 1, is_primary = primaryOccupancy == 1, rate = "0.00" },
                    new { occupancy = 2, is_primary = primaryOccupancy == 2, rate = "0.00" } } },
            relationships = new { property = new { data = new { id = PropertyId } },
                room_type = new { data = new { id = roomTypeId } } }
        };
    }

    private static ChannexBookingData Booking() => new(RevisionId, BookingId, PropertyId, "new", "Booking.com", "OTA-123", "TRY", "Test Guest", "", "", "2026-10-01", "2026-10-03", 230m,
        [new(RoomTypeId, "rate", "2026-10-01", "2026-10-03", 230m, 2, 0)]);
    private static ChannexOptions Options() => new() { PropertyId = PropertyId, ApiKey = "test-key" };
    private static ChannexBookingService Service(ApplicationDbContext db, HttpClient http) => new(db, new ChannexStagingClient(http), new EphemeralDataProtectionProvider(),
        new IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()),
            IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext()));
    private static async Task<ApplicationDbContext> DatabaseAsync()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        var db = new ApplicationDbContext(options, IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext());
        db.Tenants.Add(new Tenant { Id = db.CurrentTenantId, Slug = "channex-test", Name = "Channex Test", IsActive = true,
            AllowedModulesJson = "[\"channel_channex\"]", ChannexWebhookEnabled = true, ChannexWebhookPropertyId = PropertyId });
        db.Rooms.Add(new Room { Id = 1, Name = "Room 101", RoomCode = "101", Capacity = 2, BasePrice = 100 });
        db.ChannelConnections.Add(new ChannelConnection { Id = 1, ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl,
            Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test",
                RoomTypes = [new ChannelRoomType { Code = "101", Title = "101 - Room 101", ExternalRoomTypeId = RoomTypeId, ExternalRatePlanId = "rate", RatePlanDisplayName = "IVA STANDARD 101",
                    Members = [new ChannelRoomTypeMember { RoomId = 1, IsActive = true }] }] }] });
        await db.SaveChangesAsync();
        return db;
    }

    private sealed class SameNameReconciliationHandler : HttpMessageHandler
    {
        private bool planExists;
        private JsonElement planAttributes;
        public int RoomCreates { get; private set; }
        public int PlanCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get && path == "properties/options")
                return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
            if (request.Method == HttpMethod.Get && path == "room_types")
                return Json(new { data = new[] { Room(RoomTypeId), Room(NewRoomTypeId) }, meta = new { total = 2 } });
            if (request.Method == HttpMethod.Get && path == "rate_plans")
                return Json(new { data = planExists ? new[] { Rate() } : [], meta = new { total = planExists ? 1 : 0 } });
            if (request.Method == HttpMethod.Post && path == "room_types")
            {
                RoomCreates++;
                throw new InvalidOperationException("Reconciliation must not create another room type");
            }
            if (request.Method == HttpMethod.Post && path == "rate_plans")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal(NewRoomTypeId, body.RootElement.GetProperty("rate_plan").GetProperty("room_type_id").GetString());
                PlanCreates++;
                planExists = true;
                planAttributes = body.RootElement.GetProperty("rate_plan").Clone();
                return Json(new { data = new { id = NewRateId } }, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected endpoint: {request.Method} {path}");
        }

        private static object Room(string id) => new
        {
            id, attributes = new { title = "Standart Oda", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
            relationships = new { property = new { data = new { id = PropertyId } } }
        };
        private object Rate() => new
        {
            id = NewRateId,
            attributes = planAttributes,
            relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = NewRoomTypeId } } }
        };
        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
    private sealed record RepairTenantContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "repair", "Repair");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }
    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{}}") };
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request)); }
}
