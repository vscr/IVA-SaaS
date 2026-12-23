using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A04ChangedPropertyPlansSendsAndReadsAriInNewScopeWithoutUsingOldQueue() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        const string changedProperty = "55555555-5555-4555-8555-555555555555";
        const string roomTypeId = "66666666-6666-4666-8666-666666666666";
        const string ratePlanId = "77777777-7777-4777-8777-777777777777";
        handler.BeforeResponse = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.AbsolutePath.EndsWith("/properties/options", StringComparison.Ordinal)
                ? Ok(new { data = new[] { new { id = changedProperty,
                    attributes = new { title = "New Hotel", currency = "TRY" } } } })
                : null);
        await using (var connecting = await TenantScopeAsync(provider))
        {
            var saved = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, Model(ChannexEnvironment.Staging, "replacement-key", false, changedProperty));
            Assert.Null(saved.Error);
        }

        await using var fresh = await TenantScopeAsync(provider);
        var services = fresh.ServiceProvider;
        var db = services.GetRequiredService<IVA.HotelManagement.Infrastructure.Data.ApplicationDbContext>();
        var options = services.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!;
        Assert.Equal(changedProperty, options.PropertyId);
        var client = services.GetRequiredService<ChannexStagingClient>();
        var sync = new ChannexSyncService(db, client, Microsoft.Extensions.Options.Options.Create(options));
        var current = await sync.ConnectionAsync(default);
        Assert.Equal(changedProperty, Assert.Single(current.Properties).ExternalPropertyId);
        var room = new Room { RoomCode = "101", Name = "Room 101", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000m };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        db.ChannelRoomTypes.Add(new ChannelRoomType { ChannelPropertyMappingId = current.Properties.Single().Id,
            Code = "101", Title = "Room 101", ExternalRoomTypeId = roomTypeId,
            ExternalRatePlanId = ratePlanId, RatePlanDisplayName = "IVA STANDARD 101", IsActive = true,
            Members = [new ChannelRoomTypeMember { RoomId = room.Id, IsActive = true }] });
        await db.SaveChangesAsync();
        var old = await db.ChannelConnections.Include(c => c.Properties)
            .SingleAsync(c => c.Properties.Any(p => p.ExternalPropertyId == PropertyId));
        Assert.NotEqual(old.Id, current.Id);
        var oldJobs = await db.ChannelSyncOutbox.AsNoTracking().Where(j => j.ChannelConnectionId == old.Id)
            .OrderBy(j => j.Id).Select(j => new { j.Id, j.Status, j.PayloadJson, j.AttemptCount }).ToListAsync();
        var oldType = await db.ChannelRoomTypes.AsNoTracking().SingleAsync(t => t.ChannelPropertyMappingId == old.Properties.Single().Id);

        handler.Requests.Clear();
        var today = options.Today;
        var availability = Enumerable.Range(0, 3).ToDictionary(i => today.AddDays(i).ToString("yyyy-MM-dd"), _ => 1);
        var restrictions = Enumerable.Range(0, 3).ToDictionary(i => today.AddDays(i).ToString("yyyy-MM-dd"),
            _ => new { rates = new[] { new { occupancy = 1, rate = "1000.00" }, new { occupancy = 2, rate = "1000.00" } } });
        handler.BeforeResponse = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            object body = (request.Method.Method, path) switch
            {
                ("GET", "properties/options") => new { data = new[] { new { id = changedProperty,
                    attributes = new { title = "New Hotel", currency = "TRY" } } } },
                ("GET", "room_types") => new { data = new[] { new { id = roomTypeId,
                    attributes = new { title = "Room 101", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
                    relationships = new { property = new { data = new { id = changedProperty } } } } }, meta = new { total = 1, limit = 100 } },
                ("GET", "rate_plans") => new { data = new[] { new { id = ratePlanId,
                    attributes = new { title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_person", rate_mode = "manual",
                        options = new[] { new { occupancy = 1, is_primary = false, rate = "0.00" }, new { occupancy = 2, is_primary = true, rate = "0.00" } } },
                    relationships = new { property = new { data = new { id = changedProperty } }, room_type = new { data = new { id = roomTypeId } } } } },
                    meta = new { total = 1, limit = 100 } },
                ("GET", "availability") => new { data = new Dictionary<string, object> { [roomTypeId] = availability } },
                ("GET", "restrictions") => new { data = new Dictionary<string, object> { [ratePlanId] = restrictions } },
                ("PUT", _) when path == $"properties/{changedProperty}" => new { data = new { id = changedProperty } },
                ("PUT", _) when path == $"room_types/{roomTypeId}" => new { data = new { id = roomTypeId } },
                ("PUT", _) when path == $"rate_plans/{ratePlanId}" => new { data = new { id = ratePlanId } },
                ("POST", "availability" or "restrictions") => new { data = new { } },
                _ => new { data = Array.Empty<object>(), meta = new { total = 0, limit = 100 } }
            };
            return Task.FromResult<HttpResponseMessage?>(Ok(body));
        };
        await sync.SyncContentAsync(default);
        var tenantContext = services.GetRequiredService<IVA.HotelManagement.Core.Interfaces.ITenantContext>();
        var bookings = new ChannexBookingService(db, client,
            services.GetRequiredService<IDataProtectionProvider>(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), tenantContext));
        var runtime = new ChannexRuntime(db, sync, bookings, client, Guard(services));
        await runtime.RunAsync(default);
        var newJobs = await db.ChannelSyncOutbox.Where(j => j.ChannelConnectionId == current.Id && j.AggregateType != "ari_change").ToListAsync();
        Assert.Contains(newJobs, j => j.Operation == ChannelSyncOperation.Availability);
        Assert.Contains(newJobs, j => j.Operation == ChannelSyncOperation.RatesAndRestrictions);
        Assert.All(newJobs, j =>
        {
            Assert.Contains(changedProperty, j.PayloadJson);
            Assert.DoesNotContain(PropertyId, j.PayloadJson);
            j.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        });
        Assert.Contains(newJobs, j => j.PayloadJson!.Contains(roomTypeId, StringComparison.Ordinal));
        Assert.Contains(newJobs, j => j.PayloadJson!.Contains(ratePlanId, StringComparison.Ordinal));
        await db.SaveChangesAsync();
        await runtime.RunAsync(default);

        var state = await db.ChannexSyncStates.SingleAsync(s => s.ChannelConnectionId == current.Id);
        Assert.NotNull(state.LastFeedPollAt);
        Assert.Equal("full", state.LastReadbackStatus);
        Assert.All(newJobs, j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));
        Assert.Equal(oldJobs, await db.ChannelSyncOutbox.AsNoTracking().Where(j => j.ChannelConnectionId == old.Id)
            .OrderBy(j => j.Id).Select(j => new { j.Id, j.Status, j.PayloadJson, j.AttemptCount }).ToListAsync());
        var oldTypeAfter = await db.ChannelRoomTypes.AsNoTracking().SingleAsync(t => t.Id == oldType.Id);
        Assert.Equal((oldType.ExternalRoomTypeId, oldType.ExternalRatePlanId),
            (oldTypeAfter.ExternalRoomTypeId, oldTypeAfter.ExternalRatePlanId));
        Assert.Contains(handler.Requests, r => r.Path.Contains($"filter[property_id]={changedProperty}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.Requests, r => r.Path == "availability");
        Assert.Contains(handler.Requests, r => r.Path == "restrictions");
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains($"filter[property_id]={PropertyId}", StringComparison.OrdinalIgnoreCase));
        Assert.All(handler.Requests, r => Assert.Equal(("staging.channex.io", "replacement-key"), (r.Host, r.Key)));
    });

    private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body)) };
}
