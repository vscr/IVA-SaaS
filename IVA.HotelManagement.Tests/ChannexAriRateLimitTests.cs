using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Fact]
    public async Task AriQueueDefersTenthRequestInRollingMinuteAndPreservesFifo()
    {
        await using var db = await DatabaseAsync();
        var options = Options();
        var today = options.Today;
        for (var i = 0; i < 10; i++)
        {
            var batch = new ChannexAriBatch("availability", [new Dictionary<string, object>
            {
                ["property_id"] = PropertyId, ["room_type_id"] = RoomTypeId,
                ["date_from"] = today.ToString("yyyy-MM-dd"), ["date_to"] = today.ToString("yyyy-MM-dd"),
                ["availability"] = i
            }]);
            db.ChannelSyncOutbox.Add(new ChannelSyncOutbox
            {
                ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability,
                IdempotencyKey = $"rate-limit-{i}", PayloadJson = JsonSerializer.Serialize(batch),
                AvailableAt = DateTime.UtcNow.AddSeconds(-1)
            });
        }
        await db.SaveChangesAsync();
        var handler = new AriRateLimitHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await db.ChannelConnections.SingleAsync();

        await service.SendPendingAsync(connection, default);
        var jobs = await db.ChannelSyncOutbox.OrderBy(j => j.Id).ToListAsync();
        Assert.Equal(9, handler.Count);
        Assert.All(jobs.Take(9), j => Assert.Equal(ChannelSyncStatus.Completed, j.Status));
        Assert.Equal(ChannelSyncStatus.Pending, jobs[9].Status);
        Assert.Equal(0, jobs[9].AttemptCount);
        await service.SendPendingAsync(connection, default);
        Assert.Equal(9, handler.Count);

        foreach (var sent in jobs.Take(9)) sent.ProcessingStartedAt = DateTime.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        await service.SendPendingAsync(connection, default);
        Assert.Equal(10, handler.Count);
        Assert.Equal(ChannelSyncStatus.Completed, jobs[9].Status);
        Assert.Equal(Enumerable.Range(0, 10), handler.Availability);
    }

    [Fact]
    public async Task AriQueueWaitsAtLeastOneMinuteAfter429()
    {
        await using var db = await DatabaseAsync();
        var options = Options();
        var today = options.Today.ToString("yyyy-MM-dd");
        var batch = new ChannexAriBatch("availability", [new Dictionary<string, object>
        {
            ["property_id"] = PropertyId, ["room_type_id"] = RoomTypeId,
            ["date_from"] = today, ["date_to"] = today, ["availability"] = 1
        }]);
        db.ChannelSyncOutbox.Add(new ChannelSyncOutbox
        {
            ChannelConnectionId = 1, Operation = ChannelSyncOperation.Availability,
            IdempotencyKey = "rate-limit-429", PayloadJson = JsonSerializer.Serialize(batch),
            AvailableAt = DateTime.UtcNow.AddSeconds(-1)
        });
        await db.SaveChangesAsync();
        var handler = new AriRateLimitHandler { FailOnce = true };
        using var http = new HttpClient(handler);
        var service = new ChannexSyncService(db, new ChannexStagingClient(http), Microsoft.Extensions.Options.Options.Create(options));
        var connection = await db.ChannelConnections.SingleAsync();

        var before = DateTime.UtcNow;
        await service.SendPendingAsync(connection, default);
        var job = await db.ChannelSyncOutbox.SingleAsync();
        Assert.Equal(ChannelSyncStatus.Failed, job.Status);
        Assert.True(job.AvailableAt >= before.AddSeconds(60));
        Assert.Equal(1, handler.Count);
        await service.SendPendingAsync(connection, default);
        Assert.Equal(1, handler.Count);
        job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        await service.SendPendingAsync(connection, default);
        Assert.Equal(2, handler.Count);
        Assert.Equal(ChannelSyncStatus.Completed, job.Status);
    }

    private sealed class AriRateLimitHandler : HttpMessageHandler
    {
        public int Count => Availability.Count;
        public List<int> Availability { get; } = [];
        public bool FailOnce { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/availability", request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Availability.Add(body.RootElement.GetProperty("values")[0].GetProperty("availability").GetInt32());
            if (FailOnce)
            {
                FailOnce = false;
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    { Content = new StringContent("{\"errors\":{\"code\":\"http_too_many_requests\"}}") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{}}") };
        }
    }
}
