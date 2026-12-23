using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Theory]
    [InlineData("price", true)]
    [InlineData("price", false)]
    [InlineData("detached-price", true)]
    [InlineData("season", true)]
    [InlineData("season-delete", true)]
    [InlineData("occupancy", true)]
    [InlineData("room-active", true)]
    [InlineData("booking", true)]
    [InlineData("booking-change", true)]
    [InlineData("booking-cancel", true)]
    [InlineData("block", true)]
    [InlineData("block-delete", true)]
    [InlineData("min-stay", true)]
    [InlineData("closure", true)]
    [InlineData("max-stay", true)]
    [InlineData("max-stay", false)]
    [InlineData("stop-sell", true)]
    [InlineData("stop-sell", false)]
    [InlineData("channel-restriction", true)]
    [InlineData("member-active", true)]
    public async Task BusinessWritesDurablyNotifyAri(string operation, bool asynchronous)
    {
        await using var db = await DatabaseAsync();
        var room = await db.Rooms.SingleAsync();
        switch (operation)
        {
            case "price": room.BasePrice = 125; break;
            case "detached-price":
                db.Entry(room).State = EntityState.Detached;
                room.BasePrice = 125; db.Rooms.Update(room); break;
            case "occupancy": room.ExtraGuestPrice = 20; break;
            case "room-active": room.IsActive = false; break;
            case "season": db.RoomPricings.Add(new RoomPricing { RoomId = 1, Price = 135 }); break;
            case "season-delete":
                var season = new RoomPricing { RoomId = 1, Price = 135 };
                db.RoomPricings.Add(season); await db.SaveChangesAsync();
                db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox); await db.SaveChangesAsync();
                db.RoomPricings.Remove(season); break;
            case "booking": db.Reservations.Add(new Reservation { RoomId = 1, GuestName = "Test" }); break;
            case "booking-change":
            case "booking-cancel":
                var booking = new Reservation { RoomId = 1, GuestName = "Test", Status = ReservationStatus.Confirmed };
                db.Reservations.Add(booking); await db.SaveChangesAsync();
                db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox); await db.SaveChangesAsync();
                if (operation == "booking-cancel") booking.Status = ReservationStatus.Cancelled;
                else booking.CheckOutDate = DateTime.Today.AddDays(5);
                break;
            case "block": db.BlockedDates.Add(new BlockedDate { RoomId = 1 }); break;
            case "block-delete":
                var block = new BlockedDate { RoomId = 1 };
                db.BlockedDates.Add(block); await db.SaveChangesAsync();
                db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox); await db.SaveChangesAsync();
                db.BlockedDates.Remove(block); break;
            case "min-stay": db.StayRestrictions.Add(new StayRestriction { RoomId = 1, MinNights = 3 }); break;
            case "closure": db.StayDayClosures.Add(new StayDayClosure { RoomId = 1, Date = DateTime.Today, ClosedToArrival = true }); break;
            // Var olan satırda yalnız en çok gece / satış durdurma değişir.
            case "max-stay":
                var stayRule = new StayRestriction { RoomId = 1, MinNights = 3 };
                db.StayRestrictions.Add(stayRule); await db.SaveChangesAsync();
                db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox); await db.SaveChangesAsync();
                stayRule.MaxNights = 5; break;
            case "stop-sell":
                var closure = new StayDayClosure { RoomId = 1, Date = DateTime.Today, ClosedToArrival = true };
                db.StayDayClosures.Add(closure); await db.SaveChangesAsync();
                db.ChannelSyncOutbox.RemoveRange(db.ChannelSyncOutbox); await db.SaveChangesAsync();
                closure.StopSell = true; break;
            case "channel-restriction":
                db.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = (await db.ChannelRoomTypes.SingleAsync()).Id, MinStayArrival = 3 }); break;
            case "member-active": (await db.ChannelRoomTypeMembers.SingleAsync()).IsActive = false; break;
        }
        if (asynchronous) await db.SaveChangesAsync(); else db.SaveChanges();
        db.ChangeTracker.Clear();
        var change = Assert.Single(await db.ChannelSyncOutbox.ToListAsync());
        Assert.Equal("ari_change", change.AggregateType);
        Assert.Equal(ChannelSyncStatus.Pending, change.Status);
        Assert.Equal(db.CurrentTenantId, change.TenantId);
        Assert.Equal(1, change.ChannelConnectionId);
    }

    [Fact]
    public async Task UnchangedAndUnrelatedFieldsDoNotTriggerAri()
    {
        await using var db = await DatabaseAsync();
        var room = await db.Rooms.SingleAsync();
        room.BasePrice = 100;
        room.Name = "Updated description";
        (await db.ChannelConnections.SingleAsync()).LastSuccessfulSyncAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        await db.SaveChangesAsync();
        Assert.Empty(await db.ChannelSyncOutbox.ToListAsync());
    }

    [Fact]
    public async Task ChangesAreBatchedAndIdleWorkerDoesNotRescanInventory()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        using var counter = new InventoryCounter(new ContentHandler());
        using var http = new HttpClient(counter);
        var options = Options(); options.HorizonDays = 2;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SyncContentAsync(default);
        var connection = await service.ConnectionAsync(default);
        await service.PlanChangesAsync(connection, default);
        var initialReads = counter.Reads;
        await service.PlanChangesAsync(connection, default);
        Assert.Equal(initialReads, counter.Reads);

        (await db.Rooms.SingleAsync()).BasePrice = 125;
        await db.SaveChangesAsync();
        (await db.Rooms.SingleAsync()).BasePrice = 150;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        connection = await service.ConnectionAsync(default);
        await service.PlanChangesAsync(connection, default);
        Assert.Equal(initialReads + 1, counter.Reads);
        var priceJobs = await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.RatesAndRestrictions).ToListAsync();
        Assert.Equal(2, priceJobs.Count); // Initial full sync and ONE delta for both price saves.
        Assert.Contains("15000", priceJobs[^1].PayloadJson!);
        Assert.All(await db.ChannelSyncOutbox.Where(j => j.AggregateType == "ari_change").ToListAsync(),
            j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));

        (await db.ChannexSyncStates.SingleAsync()).LastFullPushAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();
        await service.PlanChangesAsync(connection, default);
        Assert.Equal(initialReads + 2, counter.Reads);
    }

    [Fact]
    public async Task ChangeArrivingDuringSnapshotIsNotSwallowed()
    {
        await using var db = await DatabaseAsync();
        db.ChannelRoomTypeMembers.RemoveRange(db.ChannelRoomTypeMembers);
        db.ChannelRoomTypes.RemoveRange(db.ChannelRoomTypes);
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        using var counter = new InventoryCounter(new ContentHandler());
        using var http = new HttpClient(counter);
        var options = Options(); options.HorizonDays = 2;
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SyncContentAsync(default);
        var connection = await service.ConnectionAsync(default);
        await service.PlanChangesAsync(connection, default);
        (await db.Rooms.SingleAsync()).BasePrice = 125; await db.SaveChangesAsync();
        counter.OnRead = async () => { (await db.Rooms.SingleAsync()).BasePrice = 150; await db.SaveChangesAsync(); };
        await service.PlanChangesAsync(connection, default);
        Assert.Single(await db.ChannelSyncOutbox.Where(j => j.AggregateType == "ari_change" && j.Status == ChannelSyncStatus.Pending).ToListAsync());
        await service.PlanChangesAsync(connection, default);
        Assert.Empty(await db.ChannelSyncOutbox.Where(j => j.AggregateType == "ari_change" && j.Status != ChannelSyncStatus.Completed).ToListAsync());
    }

    [Fact]
    public async Task AriResponsesRetainTaskEvidenceInLegacyReadablePayload()
    {
        await using var db = await DatabaseAsync();
        var taskId = Guid.NewGuid().ToString("D");
        var options = Options();
        var batch = new ChannexAriBatch("availability", [new Dictionary<string, object>
        {
            ["property_id"] = PropertyId, ["room_type_id"] = RoomTypeId,
            ["date_from"] = options.Today.ToString("yyyy-MM-dd"), ["date_to"] = options.Today.ToString("yyyy-MM-dd"), ["availability"] = 1
        }]);
        db.ChannelSyncOutbox.Add(new ChannelSyncOutbox { ChannelConnectionId = 1, IdempotencyKey = "task-evidence",
            Operation = ChannelSyncOperation.Availability, PayloadJson = JsonSerializer.Serialize(batch), AvailableAt = DateTime.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(new { data = new[] { new { id = taskId, type = "task" } } })) }));
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        await service.SendPendingAsync(await db.ChannelConnections.SingleAsync(), default);
        db.ChangeTracker.Clear();
        var job = await db.ChannelSyncOutbox.SingleAsync();
        Assert.Equal(ChannelSyncStatus.Completed, job.Status);
        Assert.Equal(taskId, Assert.Single(ChannexTaskEvidence.FromPayload(job.PayloadJson)));
        using var legacy = JsonDocument.Parse(job.PayloadJson!);
        Assert.Equal("availability", legacy.RootElement.GetProperty("Endpoint").GetString());
        Assert.Equal(1, legacy.RootElement.GetProperty("Values").GetArrayLength());
    }

    [Theory]
    [InlineData("{\"data\":{}}")]
    [InlineData("{\"data\":[{\"id\":\"invalid\",\"type\":\"task\"}]}")]
    [InlineData("{\"data\":[{\"id\":\"11111111-1111-4111-8111-111111111111\",\"type\":\"booking\"}]}")]
    public void MissingOrUnrelatedResponsesAreNotCertificationEvidence(string json)
    {
        using var document = JsonDocument.Parse(json);
        Assert.Empty(ChannexTaskEvidence.FromResponse(document.RootElement));
        Assert.Empty(ChannexTaskEvidence.FromPayload(json));
        Assert.Empty(ChannexTaskEvidence.FromPayload("malformed"));
    }

    private sealed class InventoryCounter(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public int Reads { get; private set; }
        public Func<Task>? OnRead { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/room_types"))
            {
                Reads++;
                var callback = OnRead; OnRead = null;
                if (callback != null) await callback();
            }
            return await base.SendAsync(request, ct);
        }
    }
}
