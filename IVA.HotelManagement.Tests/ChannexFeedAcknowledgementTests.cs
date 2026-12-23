using System.Net;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Theory]
    [InlineData("new")]
    [InlineData("modified")]
    [InlineData("cancelled")]
    public async Task ResentFeedRevisionIsAcknowledgedWithoutApplyingTheBookingAgain(string status)
    {
        await using var db = await DatabaseAsync();
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);
        var original = Booking();
        await service.ReceiveAsync(1, original, Options(), default);
        var target = original;
        if (status != "new")
        {
            target = original with { RevisionId = Guid.NewGuid().ToString(), Status = status };
            handler.LatestBooking = target;
            await service.ReceiveAsync(1, target, Options(), default);
        }
        var reservation = await db.Reservations.SingleAsync();
        reservation.GuestName = "Operator correction";
        reservation.TotalPrice = 777m;
        await db.SaveChangesAsync();
        var before = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync(r => r.ExternalRevisionId == target.RevisionId);
        var jobs = await db.ChannelSyncOutbox.CountAsync();
        var issues = await db.ChannelSyncIssues.CountAsync();
        var acknowledgements = handler.Acknowledgements;
        var expectedStatus = reservation.Status;
        db.ChangeTracker.Clear();
        // The persisted payload wins even if the repeated envelope tries to change the booking.
        handler.Pending = target with { BookingId = Guid.NewGuid().ToString(), Status = "new", GuestName = "Repeated envelope" };

        await service.PollAsync(await db.ChannelConnections.SingleAsync(), Options(), default);

        Assert.Null(handler.Pending);
        Assert.Equal(acknowledgements + 1, handler.Acknowledgements);
        var after = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync(r => r.Id == before.Id);
        Assert.Equal(before.ProcessedAt, after.ProcessedAt);
        Assert.Equal(before.ProtectedPayload, after.ProtectedPayload);
        Assert.NotNull(after.AcknowledgedAt);
        Assert.Null(after.LastError);
        Assert.Equal(status == "new" ? 1 : 2, await db.ChannelBookingRevisions.CountAsync());
        var unchanged = await db.Reservations.AsNoTracking().SingleAsync();
        Assert.Equal(reservation.Id, unchanged.Id);
        Assert.Equal(expectedStatus, unchanged.Status);
        Assert.Equal("Operator correction", unchanged.GuestName);
        Assert.Equal(777m, unchanged.TotalPrice);
        Assert.Equal(jobs, await db.ChannelSyncOutbox.CountAsync());
        Assert.Equal(issues, await db.ChannelSyncIssues.CountAsync());
    }

    [Fact]
    public async Task FailedFeedReackIsDurablyPendingAndLocalRetryOnlyAcknowledges()
    {
        await using var db = await DatabaseAsync();
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        var original = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync();
        var jobs = await db.ChannelSyncOutbox.CountAsync();
        handler.Pending = Booking();
        handler.FailAcknowledgement = true;

        await service.PollAsync(await db.ChannelConnections.SingleAsync(), Options(), default);

        db.ChangeTracker.Clear();
        var failed = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync();
        Assert.Equal(original.ProcessedAt, failed.ProcessedAt);
        Assert.Null(failed.AcknowledgedAt);
        Assert.Contains("ACK gönderilemedi", failed.LastError);
        Assert.Single(await db.ChannelSyncIssues.Where(i => i.IssueType == "ack_error" && !i.IsResolved).ToListAsync());
        handler.FailAcknowledgement = false;

        await service.RetryAsync(failed.Id, Options(), default);

        db.ChangeTracker.Clear();
        var retried = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync();
        Assert.NotNull(retried.AcknowledgedAt);
        Assert.Equal(original.ProcessedAt, retried.ProcessedAt);
        Assert.Null(retried.LastError);
        Assert.Null(handler.Pending);
        Assert.Equal(3, handler.AckAttempts);
        Assert.Equal(2, handler.Acknowledgements);
        Assert.Single(await db.Reservations.ToListAsync());
        Assert.Equal(jobs, await db.ChannelSyncOutbox.CountAsync());
        Assert.Empty(await db.ChannelSyncIssues.Where(i => i.IssueType == "ack_error" && !i.IsResolved).ToListAsync());
    }

    [Fact]
    public async Task ResentFeedRevisionAwaitingBusinessReviewIsReacknowledgedWithoutLosingTheError()
    {
        await using var db = await DatabaseAsync();
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);
        var unmatched = Booking() with { Rooms = [Booking().Rooms[0] with { RoomTypeId = Guid.NewGuid().ToString() }] };
        await service.ReceiveAsync(1, unmatched, Options(), default);
        var before = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync();
        Assert.Null(before.ProcessedAt);
        Assert.NotNull(before.AcknowledgedAt);
        Assert.NotNull(before.LastError);
        handler.Pending = unmatched;

        await service.PollAsync(await db.ChannelConnections.SingleAsync(), Options(), default);

        var after = await db.ChannelBookingRevisions.AsNoTracking().SingleAsync();
        Assert.Equal(2, handler.Acknowledgements);
        Assert.Null(handler.Pending);
        Assert.Null(after.ProcessedAt);
        Assert.NotNull(after.AcknowledgedAt);
        Assert.Equal(before.LastError, after.LastError);
        Assert.Equal(before.AttemptCount, after.AttemptCount);
        Assert.Empty(await db.Reservations.ToListAsync());
        Assert.Single(await db.ChannelSyncIssues.Where(i => i.IssueType == "booking_error" && !i.IsResolved).ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FeedReackIsCommittedBeforeHttpAndSurvivesAContextRestart()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var platform = new ApplicationDbContext(options);
        var protection = new EphemeralDataProtectionProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var tenant = SingleTenantCompatibility.CreateContext();
        var data = Booking() with { Status = "cancelled", Rooms = [] };
        var processedAt = DateTime.UtcNow.AddMinutes(-5);
        try
        {
            await platform.Database.MigrateAsync();
            int connectionId;
            int revisionId;
            await using (var seed = new ApplicationDbContext(options, tenant))
            {
                seed.Tenants.Add(new Tenant { Id = tenant.Tenant.Id, Slug = "feed-reack", Name = "Feed reack", IsActive = true });
                var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                    DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl };
                var revision = new ChannelBookingRevision
                {
                    ChannelConnection = connection, ExternalRevisionId = data.RevisionId, ExternalBookingId = data.BookingId,
                    UniqueBookingId = "channex:" + data.BookingId, ChannelCode = "channex",
                    ReceivedAt = processedAt, ProcessedAt = processedAt, AcknowledgedAt = processedAt,
                    Status = ChannelBookingRevisionStatus.Cancelled,
                    ProtectedPayload = protection.CreateProtector("IVA.Channex.NormalizedBooking.v1").Protect(JsonSerializer.Serialize(data))
                };
                seed.ChannelBookingRevisions.Add(revision);
                await seed.SaveChangesAsync();
                connectionId = connection.Id;
                revisionId = revision.Id;
            }
            using var handler = new ResentRevisionFeedHandler { Pending = data, FailAcknowledgement = true };
            handler.BeforeAcknowledgement = async () =>
            {
                // A different connection sees the pending ACK before any request leaves the process.
                await using var observer = new ApplicationDbContext(options, tenant);
                var saved = await observer.ChannelBookingRevisions.AsNoTracking().SingleAsync();
                Assert.Null(saved.AcknowledgedAt);
                Assert.NotNull(saved.ProcessedAt);
            };
            using var http = new HttpClient(handler);
            await using (var first = new ApplicationDbContext(options, tenant))
            {
                var service = new ChannexBookingService(first, new ChannexStagingClient(http), protection,
                    new TenantMemoryCache(memory, tenant));
                await service.PollAsync(await first.ChannelConnections.SingleAsync(c => c.Id == connectionId), Options(), default);
            }
            handler.FailAcknowledgement = false;
            await using (var restarted = new ApplicationDbContext(options, tenant))
            {
                var saved = await restarted.ChannelBookingRevisions.SingleAsync();
                Assert.Null(saved.AcknowledgedAt);
                Assert.Contains("ACK gönderilemedi", saved.LastError);
                var service = new ChannexBookingService(restarted, new ChannexStagingClient(http), protection,
                    new TenantMemoryCache(memory, tenant));
                await service.RetryAsync(revisionId, Options(), default);
            }
            await using var verify = new ApplicationDbContext(options, tenant);
            var result = await verify.ChannelBookingRevisions.SingleAsync();
            Assert.NotNull(result.AcknowledgedAt);
            Assert.Null(result.LastError);
            Assert.Equal(processedAt.Ticks / 10, result.ProcessedAt!.Value.Ticks / 10);
            Assert.Empty(await verify.Reservations.ToListAsync());
            Assert.Empty(await verify.ChannelSyncOutbox.ToListAsync());
            Assert.Empty(await verify.ChannelSyncIssues.Where(i => !i.IsResolved).ToListAsync());
            Assert.Equal(2, handler.AckAttempts);
            Assert.Null(handler.Pending);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed class ResentRevisionFeedHandler : HttpMessageHandler
    {
        public ChannexBookingData? Pending { get; set; }
        public ChannexBookingData? LatestBooking { get; set; }
        public int BookingReads { get; private set; }
        public Action? OnBookingRead { get; set; }
        public bool FailAcknowledgement { get; set; }
        public int Acknowledgements { get; private set; }
        public int AckAttempts { get; private set; }
        public Func<Task>? BeforeAcknowledgement { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/booking_revisions/feed", StringComparison.Ordinal))
            {
                Assert.Contains("filter[property_id]=" + PropertyId, Uri.UnescapeDataString(request.RequestUri.Query));
                var data = Pending is { } booking ? new[] { Envelope(booking) } : [];
                return Json(new { data, meta = new { total = data.Length, limit = 100 } });
            }
            if (request.Method == HttpMethod.Get && LatestBooking is { } latest
                && path.EndsWith($"/bookings/{latest.BookingId}", StringComparison.Ordinal))
            {
                BookingReads++;
                OnBookingRead?.Invoke();
                return BookingHead(latest);
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("/ack", path);
            AckAttempts++;
            if (BeforeAcknowledgement != null) await BeforeAcknowledgement();
            if (FailAcknowledgement)
                return Json(new { errors = new { code = "bad_request" } }, HttpStatusCode.BadRequest);
            Acknowledgements++;
            if (Pending is { } pending)
            {
                Assert.EndsWith($"/booking_revisions/{Guid.Parse(pending.RevisionId):D}/ack", path);
                Pending = null;
            }
            return Json(new { meta = new { message = "Success" } });
        }

        private static object Envelope(ChannexBookingData data) => new
        {
            id = data.RevisionId,
            attributes = new
            {
                booking_id = data.BookingId, property_id = data.PropertyId, status = data.Status,
                ota_name = data.Ota, ota_reservation_code = data.OtaCode, currency = data.Currency,
                customer = new { name = data.GuestName }, arrival_date = data.Arrival,
                departure_date = data.Departure, amount = data.Amount,
                rooms = data.Rooms.Select(r => new
                {
                    room_type_id = r.RoomTypeId, rate_plan_id = r.RatePlanId,
                    checkin_date = r.Arrival, checkout_date = r.Departure, amount = r.Amount,
                    occupancy = new { adults = r.Adults, children = r.Children }
                }).ToArray()
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }

    private static HttpResponseMessage BookingHead(ChannexBookingData booking) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            data = new { id = booking.BookingId, attributes = new { revision_id = booking.RevisionId, property_id = booking.PropertyId } }
        }), Encoding.UTF8, "application/json")
    };
}
