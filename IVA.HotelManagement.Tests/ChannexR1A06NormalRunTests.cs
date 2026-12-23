using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    private const string R1A06RoomType = "33333333-3333-4333-8333-333333333333";
    private const string R1A06RatePlan = "44444444-4444-4444-8444-444444444444";

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A06ActiveWorkerReceivesAcknowledgesAndPlansAriUnderTenantLock() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        var remote = new R1A06Remote(provider, handler);
        var scopes = new R1A09WorkerScopes(provider);
        var dispatcher = new TenantJobDispatcher(scopes, provider.GetRequiredService<IConfiguration>(),
            NullLogger<TenantJobDispatcher>.Instance);
        using var worker = new ChannexWorker(dispatcher, NullLogger<ChannexWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await scopes.BeforeRuntime.Task.WaitAsync(TimeSpan.FromSeconds(20));
            scopes.Release.Set();
            await scopes.RuntimeFinished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { scopes.Release.Set(); await worker.StopAsync(default); }

        await using (var planned = await TenantScopeAsync(provider))
        {
            var plannedDb = planned.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var plannedJobs = await plannedDb.ChannelSyncOutbox.Where(j => j.AggregateType != "ari_change").ToListAsync();
            Assert.Contains(plannedJobs, j => j.Operation == ChannelSyncOperation.Availability);
            Assert.Contains(plannedJobs, j => j.Operation == ChannelSyncOperation.RatesAndRestrictions);
            Assert.All(plannedJobs, j => Assert.Equal(ChannelSyncStatus.Pending, j.Status));
            foreach (var job in plannedJobs) job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
            await plannedDb.SaveChangesAsync();
        }

        var secondScopes = new R1A09WorkerScopes(provider);
        var secondDispatcher = new TenantJobDispatcher(secondScopes, provider.GetRequiredService<IConfiguration>(),
            NullLogger<TenantJobDispatcher>.Instance);
        using var secondWorker = new ChannexWorker(secondDispatcher, NullLogger<ChannexWorker>.Instance);
        await secondWorker.StartAsync(default);
        try
        {
            await secondScopes.BeforeRuntime.Task.WaitAsync(TimeSpan.FromSeconds(20));
            secondScopes.Release.Set();
            await secondScopes.RuntimeFinished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally { secondScopes.Release.Set(); await secondWorker.StopAsync(default); }

        await using var verify = await TenantScopeAsync(provider);
        var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var revision = await db.ChannelBookingRevisions.SingleAsync();
        Assert.NotNull(revision.ProcessedAt);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.True(remote.Acked);
        Assert.True(remote.LockChecked);
        Assert.Equal(1, scopes.GuardCalls);
        Assert.Equal(1, secondScopes.GuardCalls);
        var jobs = await db.ChannelSyncOutbox.ToListAsync();
        Assert.Contains(jobs, j => j.Operation == ChannelSyncOperation.Availability);
        Assert.Contains(jobs, j => j.Operation == ChannelSyncOperation.RatesAndRestrictions);
        Assert.All(jobs, j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.Contains(handler.Requests, r => r.Path == "availability");
        Assert.Contains(handler.Requests, r => r.Path == "restrictions");
        Assert.All(handler.Requests, r => Assert.Equal(("staging.channex.io", StagingKey), (r.Host, r.Key)));
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task R1A06ManualRunSendsPlannedAriAndReadsBackUnderTenantLock() => WithPostgresAsync(async (provider, handler, _) =>
    {
        await R1A06SeedAsync(provider);
        var remote = new R1A06Remote(provider, handler);
        await using var manual = await TenantScopeAsync(provider);
        var controller = Controller(manual.ServiceProvider);
        await controller.Run(default); // receive + ACK + durable plan
        Assert.Null(controller.TempData["ChannexError"]);
        Assert.NotNull(controller.TempData["ChannexMessage"]);
        var db = manual.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var jobs = await db.ChannelSyncOutbox.ToListAsync();
        Assert.Contains(jobs, j => j.Operation == ChannelSyncOperation.Availability);
        Assert.Contains(jobs, j => j.Operation == ChannelSyncOperation.RatesAndRestrictions);
        foreach (var job in jobs) job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        controller.TempData.Clear();
        await controller.Run(default); // send due stock/prices + full readback
        Assert.Null(controller.TempData["ChannexError"]);
        Assert.NotNull(controller.TempData["ChannexMessage"]);
        Assert.All(jobs, j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));
        Assert.Equal("full", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.True(remote.Acked);
        Assert.True(remote.LockChecked);
        Assert.Contains(handler.Requests, r => r.Path == "availability");
        Assert.Contains(handler.Requests, r => r.Path == "restrictions");
        Assert.All(handler.Requests, r => Assert.Equal(("staging.channex.io", StagingKey), (r.Host, r.Key)));
    });

    private static async Task R1A06SeedAsync(ServiceProvider provider)
    {
        await SeedAsync(provider);
        await using var scope = await TenantScopeAsync(provider);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var type = await db.ChannelRoomTypes.SingleAsync();
        type.Title = "Room 101";
        type.Members.Add(new ChannelRoomTypeMember { Room = new Room
            { RoomCode = "101", Name = "Room 101", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000m }, IsActive = true });
        db.ChannelSyncOutbox.RemoveRange(await db.ChannelSyncOutbox.ToListAsync()); // SeedAsync's placeholder payloads are not ARI.
        await db.SaveChangesAsync();
    }

    private sealed class R1A06Remote
    {
        private readonly ServiceProvider provider;
        private bool acked;
        public bool Acked => acked;
        public bool LockChecked { get; private set; }
        public R1A06Remote(ServiceProvider provider, Recorder handler)
        {
            this.provider = provider;
            handler.BeforeResponse = RespondAsync;
        }

        private async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await using (var other = await TenantScopeAsync(provider))
            await using (var gate = new ChannexDatabaseLock(other.ServiceProvider.GetRequiredService<ApplicationDbContext>()))
                await Assert.ThrowsAsync<ChannexStagingException>(() => gate.AcquireAsync(ct));
            LockChecked = true;
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
                TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul")));
            var days = Enumerable.Range(0, 3).Select(i => today.AddDays(i).ToString("yyyy-MM-dd")).ToArray();
            object body = (request.Method.Method, path) switch
            {
                ("GET", "properties/options") => new { data = new[] { new { id = PropertyId,
                    attributes = new { title = "Hotel", currency = "TRY" } } } },
                ("GET", "room_types") => new { data = new[] { new { id = R1A06RoomType,
                    attributes = new { title = "Room 101", count_of_rooms = 1, occ_adults = 2, room_kind = "room" },
                    relationships = new { property = new { data = new { id = PropertyId } } } } }, meta = new { total = 1, limit = 100 } },
                ("GET", "rate_plans") => new { data = new[] { new { id = R1A06RatePlan,
                    attributes = new { title = "IVA STANDARD 101", currency = "TRY", sell_mode = "per_person", rate_mode = "manual",
                        options = new[] { new { occupancy = 1, is_primary = false, rate = "0.00" }, new { occupancy = 2, is_primary = true, rate = "0.00" } } },
                    relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = R1A06RoomType } } } } },
                    meta = new { total = 1, limit = 100 } },
                ("GET", "booking_revisions/feed") => Feed(),
                ("POST", _) when path.EndsWith("/ack", StringComparison.Ordinal) => Ack(),
                ("POST", "availability" or "restrictions") => new { data = new { } },
                ("GET", "availability") => new { data = new Dictionary<string, object> { [R1A06RoomType] = days.ToDictionary(d => d, _ => 1) } },
                ("GET", "restrictions") => new { data = new Dictionary<string, object> { [R1A06RatePlan] = days.ToDictionary(d => d,
                    _ => new { rates = new[] { new { occupancy = 1, rate = "1000.00" }, new { occupancy = 2, rate = "1000.00" } } }) } },
                _ => throw new InvalidOperationException($"Unexpected R1A06 request: {request.Method} {path}")
            };
            return Ok(body);
        }

        private object Ack() { acked = true; return new { data = new { } }; }
        private object Feed() => new { data = acked ? Array.Empty<object>() : new object[] { new
        {
            id = "77777777-7777-4777-8777-777777777777", attributes = new
            {
                booking_id = "88888888-8888-4888-8888-888888888888", property_id = PropertyId, status = "new",
                currency = "TRY", ota_name = "Booking.com", ota_reservation_code = "R1A06-BOOKING",
                arrival_date = "2030-01-01", departure_date = "2030-01-03", amount = "2000.00",
                customer = new { name = "Synthetic", surname = "Guest" }, rooms = new[] { new
                {
                    room_type_id = R1A06RoomType, rate_plan_id = R1A06RatePlan,
                    checkin_date = "2030-01-01", checkout_date = "2030-01-03", amount = "2000.00",
                    occupancy = new { adults = 2 }
                } }
            }
        } }, meta = new { total = acked ? 0 : 1, limit = 100 } };
    }
}
