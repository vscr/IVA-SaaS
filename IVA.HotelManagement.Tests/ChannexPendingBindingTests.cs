using System.Net;
using System.Reflection;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

// B4: whether a pending (uncertain) create still needs a manual binding is decided from the live remote inventory,
// so a stored id that was deleted in Channex no longer blocks the controlled binding.
public sealed class ChannexPendingBindingTests
{
    private const string PropertyId = "11111111-1111-1111-1111-111111111111";
    private const string OldRoomId = "00000000-0000-4000-8000-0000000000b4";
    private const string OldRateId = "00000000-0000-4000-8000-0000000000c4";
    private const string NewRoomId = "22222222-2222-4222-8222-222222222222";
    private const string NewRateId = "66666666-6666-4666-8666-666666666666";
    private const string OtherRoomId = "77777777-7777-4777-8777-777777777777";
    private const string RoomTitle = "Standart Oda";

    // ---------- AT-B4-1 ----------
    [Fact]
    public async Task DeletedOldIdAsksForBindingAndBindsToTheEvidencedCandidate()
    {
        var remote = new Inventory { Rooms = { Room(NewRoomId) } }; // the old room (and its plan) were deleted remotely
        await using var db = await DatabaseAsync(type =>
        {
            type.ExternalRoomTypeId = OldRoomId; type.RoomTypeCreatePending = true;
            type.RoomTypeCreateBaselineJson = "[]"; type.RoomTypeCreateSignature = RoomSignature(RoomTitle, 1, 2);
            type.ExternalRatePlanId = OldRateId;
        });
        var type = await db.ChannelRoomTypes.SingleAsync();
        var (stale, unrelated) = await QueueJobsAsync(db, OldRoomId);
        var service = Service(db, remote);

        var pending = (await service.PendingBindingsAsync(type.ChannelPropertyMappingId, default))[type.Id];
        Assert.True(pending.NeedsRoomBinding);                 // a stored id exists, but it is gone remotely
        Assert.Contains(pending.Candidates, c => c.RemoteId == NewRoomId && c.Kind == "room");

        var wrong = await Assert.ThrowsAsync<ChannexStagingException>(() => service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, OldRoomId, null, default));
        Assert.Equal("Uzak oda tipi bu property'de bulunamadı.", wrong.Message);
        var result = await service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, NewRoomId, null, default);

        Assert.True(result.RatePlanRepairRequired);            // the plan died with the old room
        db.ChangeTracker.Clear();
        var bound = await db.ChannelRoomTypes.SingleAsync();
        Assert.Equal(NewRoomId, bound.ExternalRoomTypeId);
        Assert.False(bound.RoomTypeCreatePending);
        var audit = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == "manual_binding");
        Assert.True(audit.IsResolved);
        Assert.Contains(OldRoomId, audit.ExternalReference);
        Assert.Contains(OldRoomId, audit.Message);
        var jobs = await db.ChannelSyncOutbox.ToDictionaryAsync(j => j.Id);
        Assert.Equal(ChannelSyncStatus.Completed, jobs[stale].Status);   // superseded without being sent
        Assert.Equal(0, jobs[stale].AttemptCount);
        Assert.Equal(ChannelSyncStatus.Pending, jobs[unrelated].Status);
        Assert.Equal(0, remote.Writes);
    }

    [Fact]
    public async Task DeletedOldRoomAndPendingPlanBindTogetherAndQueueAFullPush()
    {
        var remote = new Inventory { Rooms = { Room(NewRoomId) }, Plans = { Plan(NewRateId, NewRoomId) } };
        await using var db = await DatabaseAsync(type =>
        {
            type.ExternalRoomTypeId = OldRoomId; type.RoomTypeCreatePending = true;
            type.RoomTypeCreateBaselineJson = "[]"; type.RoomTypeCreateSignature = RoomSignature(RoomTitle, 1, 2);
            type.ExternalRatePlanId = OldRateId; type.RatePlanCreatePending = true;
        });
        var type = await db.ChannelRoomTypes.SingleAsync();
        var service = Service(db, remote);

        var pending = (await service.PendingBindingsAsync(type.ChannelPropertyMappingId, default))[type.Id];
        Assert.True(pending.NeedsRoomBinding);
        Assert.True(pending.NeedsRateBinding);
        var misuse = await Assert.ThrowsAsync<ChannexStagingException>(() => service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, NewRateId, null, default));
        Assert.Equal("Uzak oda tipi bu property'de bulunamadı.", misuse.Message); // a plan id is not a room id

        var result = await service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, NewRoomId, NewRateId, default);

        Assert.False(result.RatePlanRepairRequired);
        db.ChangeTracker.Clear();
        var bound = await db.ChannelRoomTypes.SingleAsync();
        Assert.Equal((NewRoomId, NewRateId, false, false), (bound.ExternalRoomTypeId, bound.ExternalRatePlanId, bound.RoomTypeCreatePending, bound.RatePlanCreatePending));
        var audit = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == "manual_binding");
        Assert.Contains(OldRoomId, audit.ExternalReference);
        Assert.Contains(OldRateId, audit.ExternalReference);
        Assert.NotEmpty(await db.ChannelSyncOutbox.Where(j => j.Status == ChannelSyncStatus.Pending).ToListAsync()); // full plan queued
        Assert.All(await db.ChannelSyncOutbox.ToListAsync(), j => Assert.DoesNotContain(OldRoomId, j.PayloadJson));
        Assert.Equal(0, remote.Writes);
    }

    // ---------- AT-B4-2 ----------
    [Fact]
    public async Task LiveOldIdNeedsNoBindingAndOnlyClearsThePendingFlag()
    {
        var remote = new Inventory { Rooms = { Room(OldRoomId) }, Plans = { Plan(OldRateId, OldRoomId) } };
        await using var db = await DatabaseAsync(type =>
        {
            type.ExternalRoomTypeId = OldRoomId; type.RoomTypeCreatePending = true;
            type.RoomTypeCreateBaselineJson = "[]"; type.RoomTypeCreateSignature = RoomSignature(RoomTitle, 1, 2);
            type.ExternalRatePlanId = OldRateId;
        });
        var type = await db.ChannelRoomTypes.SingleAsync();
        var service = Service(db, remote);

        var pending = (await service.PendingBindingsAsync(type.ChannelPropertyMappingId, default))[type.Id];
        Assert.False(pending.NeedsRoomBinding);
        Assert.False(pending.NeedsRateBinding);
        Assert.Empty(pending.Candidates);

        var result = await service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, null, null, default);

        Assert.False(result.RatePlanRepairRequired);
        db.ChangeTracker.Clear();
        var bound = await db.ChannelRoomTypes.SingleAsync();
        Assert.Equal((OldRoomId, OldRateId, false), (bound.ExternalRoomTypeId, bound.ExternalRatePlanId, bound.RoomTypeCreatePending));
        Assert.Empty(await db.ChannelSyncIssues.Where(i => i.IssueType == "manual_binding").ToListAsync()); // nothing replaced
        Assert.Equal(0, remote.Writes);
    }

    [Fact]
    public async Task IdOwnedByAnotherLocalTypeIsRejected()
    {
        var remote = new Inventory { Rooms = { Room(NewRoomId), Room(OtherRoomId) } };
        await using var db = await DatabaseAsync(type =>
        {
            type.ExternalRoomTypeId = OldRoomId; type.RoomTypeCreatePending = true;
            type.RoomTypeCreateBaselineJson = "[]"; type.RoomTypeCreateSignature = RoomSignature(RoomTitle, 1, 2);
        });
        var type = await db.ChannelRoomTypes.SingleAsync();
        db.Rooms.Add(new Room { Id = 2, Name = "Room 102", RoomCode = "102", Capacity = 2, BasePrice = 100 });
        db.ChannelRoomTypes.Add(new ChannelRoomType { ChannelPropertyMappingId = type.ChannelPropertyMappingId, Code = "102", Title = "Diğer",
            ExternalRoomTypeId = OtherRoomId, IsActive = true, Members = [new ChannelRoomTypeMember { RoomId = 2, IsActive = true }] });
        await db.SaveChangesAsync();
        var service = Service(db, remote);

        var pending = (await service.PendingBindingsAsync(type.ChannelPropertyMappingId, default))[type.Id];
        Assert.DoesNotContain(pending.Candidates, c => c.RemoteId == OtherRoomId);  // claimed ids are never offered
        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, OtherRoomId, null, default));

        Assert.Equal("Bu uzak oda tipi başka bir yerel tipe bağlı; eşleştirilemez.", error.Message);
        db.ChangeTracker.Clear();
        var unchanged = await db.ChannelRoomTypes.SingleAsync(t => t.Id == type.Id);
        Assert.Equal((OldRoomId, true), (unchanged.ExternalRoomTypeId, unchanged.RoomTypeCreatePending));
    }

    // ---------- helpers ----------
    private static string RoomSignature(string title, int count, int adults) =>
        (string)typeof(ChannexSyncService).GetMethod("RoomSignature", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [title, count, adults])!;

    private static async Task<(int Stale, int Unrelated)> QueueJobsAsync(ApplicationDbContext db, string staleId)
    {
        var stale = new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability, IdempotencyKey = "channex:stale",
            PayloadJson = $"{{\"Values\":[{{\"room_type_id\":\"{staleId}\"}}]}}", AvailableAt = DateTime.UtcNow };
        var unrelated = new ChannelSyncOutbox { ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability, IdempotencyKey = "channex:other",
            PayloadJson = "{\"Values\":[{\"room_type_id\":\"someone-else\"}]}", AvailableAt = DateTime.UtcNow };
        db.ChannelSyncOutbox.AddRange(stale, unrelated);
        await db.SaveChangesAsync();
        return (stale.Id, unrelated.Id);
    }

    private static ChannexSyncService Service(ApplicationDbContext db, Inventory remote) =>
        new(db, new ChannexStagingClient(new HttpClient(remote)), Microsoft.Extensions.Options.Options.Create(new ChannexOptions { PropertyId = PropertyId, ApiKey = "test-key", HorizonDays = 3 }));

    private static async Task<ApplicationDbContext> DatabaseAsync(Action<ChannelRoomType> configure)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        var db = new ApplicationDbContext(options, SingleTenantCompatibility.CreateContext());
        db.Rooms.Add(new Room { Id = 1, Name = "Room 101", RoomCode = "101", Capacity = 2, BasePrice = 100 });
        var type = new ChannelRoomType { Code = "101", Title = RoomTitle, RatePlanDisplayName = "IVA STANDARD 101", IsActive = true,
            Members = [new ChannelRoomTypeMember { RoomId = 1, IsActive = true }] };
        configure(type);
        db.ChannelConnections.Add(new ChannelConnection { Id = 1, ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test",
            ApiBaseUrl = ChannexStagingClient.BaseUrl, Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test", RoomTypes = [type] }] });
        await db.SaveChangesAsync();
        return db;
    }

    private static object Room(string id) => new
    {
        id, attributes = new { title = RoomTitle, count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
        relationships = new { property = new { data = new { id = PropertyId } } }
    };

    private static object Plan(string id, string roomId) => new
    {
        id, attributes = new { title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_room", rate_mode = "manual" },
        relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = roomId } } }
    };

    // Read-only fake Channex inventory; any write is counted (none is expected from binding).
    private sealed class Inventory : HttpMessageHandler
    {
        public List<object> Rooms { get; } = new();
        public List<object> Plans { get; } = new();
        public int Writes { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Get) { Writes++; throw new InvalidOperationException("Unexpected write: " + request.RequestUri); }
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            object response = path switch
            {
                "properties/options" => new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } },
                "room_types" => new { data = Rooms, meta = new { total = Rooms.Count } },
                "rate_plans" => new { data = Plans, meta = new { total = Plans.Count } },
                _ => throw new InvalidOperationException("Unexpected endpoint: " + path)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(response)) });
        }
    }
}
