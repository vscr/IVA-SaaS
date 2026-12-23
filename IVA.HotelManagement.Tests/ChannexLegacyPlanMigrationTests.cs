using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task LegacyPlanMigrationRequiresZeroChannelsAndKeepsOldPlan(int channels, bool succeeds)
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new LegacyMigrationHandler { Channels = channels };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        var mappingId = type.ChannelPropertyMappingId;

        if (succeeds)
        {
            await service.MigrateLegacyRatePlanAsync(mappingId, type.Id, default);
            Assert.Equal(NewRateId, type.ExternalRatePlanId);
            Assert.Equal("IVA STANDARD 101 OBP", type.RatePlanDisplayName);
            Assert.False(type.RatePlanCreatePending);
        }
        else
        {
            var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.MigrateLegacyRatePlanAsync(mappingId, type.Id, default));
            Assert.Contains("bağlı OTA", error.Message);
            Assert.Equal(OldRateId, type.ExternalRatePlanId);
        }
        Assert.Equal(succeeds ? 1 : 0, handler.Creates);
        var remote = await new ChannexStagingClient(http).GetInventoryAsync("test-key", new ChannexTestProperty(PropertyId, "Test", "TRY"), default);
        Assert.Contains(remote.RatePlans, p => p.Id == OldRateId);
    }

    [Fact]
    public async Task LegacyMigrationRecoversLostCreateResponseWithoutDuplicatePost()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new LegacyMigrationHandler { LoseCreateResponse = true };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        await service.MigrateLegacyRatePlanAsync(type.ChannelPropertyMappingId, type.Id, default);
        Assert.Equal(1, handler.Creates);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
    }

    [Fact]
    public async Task LegacyMigrationKeepsOldBindingIfNewPlanLosesOccupancies()
    {
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.ExternalRatePlanId = OldRateId;
        await db.SaveChangesAsync();
        var handler = new LegacyMigrationHandler { DropOccupancies = true };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(Options()));
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.MigrateLegacyRatePlanAsync(type.ChannelPropertyMappingId, type.Id, default));
        Assert.Equal(OldRateId, type.ExternalRatePlanId);
        Assert.True(type.RatePlanCreatePending);
        var repair = await Assert.ThrowsAsync<ChannexStagingException>(() => service.RepairContentAsync(type.ChannelPropertyMappingId, type.Id, default));
        Assert.Contains("geçişi bekliyor", repair.Message);
        var bind = await Assert.ThrowsAsync<ChannexStagingException>(() => service.BindPendingRemoteAsync(type.ChannelPropertyMappingId, type.Id, null, NewRateId, default));
        Assert.Contains("geçişi bekliyor", bind.Message);
        handler.DropOccupancies = false;
        await service.MigrateLegacyRatePlanAsync(type.ChannelPropertyMappingId, type.Id, default);
        Assert.Equal(1, handler.Creates);
        Assert.Equal(NewRateId, type.ExternalRatePlanId);
    }

    private sealed class LegacyMigrationHandler : HttpMessageHandler
    {
        public int Channels { get; set; }
        public bool LoseCreateResponse { get; set; }
        public bool DropOccupancies { get; set; }
        public int Creates { get; private set; }
        public int Puts { get; private set; }
        public JsonElement? Replacement => replacement;
        private JsonElement? replacement;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get)
            {
                if (path == "properties/options") return Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } });
                if (path == $"properties/{PropertyId}") return Json(new { data = new { id = PropertyId, attributes = new { acc_channels_count = Channels } } });
                if (path == "room_types") return Json(new { data = new[] { new { id = RoomTypeId,
                    attributes = new { title = "101 - Room 101", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
                    relationships = new { property = new { data = new { id = PropertyId } } } } }, meta = new { total = 1 } });
                if (path == "rate_plans")
                {
                    var plans = new List<object> { Plan(OldRateId, new { title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_room", rate_mode = "manual", options = Array.Empty<object>() }) };
                    if (replacement is { } saved) plans.Add(Plan(NewRateId, saved));
                    return Json(new { data = plans, meta = new { total = plans.Count } });
                }
            }
            if (request.Method == HttpMethod.Post && path == "rate_plans")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                replacement = DropOccupancies
                    ? JsonSerializer.SerializeToElement(new { title = "IVA STANDARD 101 OBP", currency = "TRY", sell_mode = "per_person", rate_mode = "manual",
                        options = new[] { new { occupancy = 2, is_primary = true } } })
                    : body.RootElement.GetProperty("rate_plan").Clone();
                Creates++;
                if (LoseCreateResponse) { LoseCreateResponse = false; throw new HttpRequestException("lost response"); }
                return Json(new { data = new { id = NewRateId } });
            }
            if (request.Method == HttpMethod.Put && path == $"rate_plans/{NewRateId}")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Puts++;
                // Channex PUT is a partial update: fields the body omits (e.g. options) keep their stored value.
                if (!DropOccupancies)
                {
                    var merged = replacement is { } before
                        ? System.Text.Json.Nodes.JsonNode.Parse(before.GetRawText())!.AsObject()
                        : new System.Text.Json.Nodes.JsonObject();
                    foreach (var property in body.RootElement.GetProperty("rate_plan").EnumerateObject())
                        merged[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
                    replacement = JsonSerializer.SerializeToElement(merged);
                }
                return Json(new { data = new { id = NewRateId } });
            }
            throw new InvalidOperationException($"Unexpected {request.Method} {path}");
        }

        private static object Plan(string id, object attributes) => new { id, attributes,
            relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = RoomTypeId } } } };
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
