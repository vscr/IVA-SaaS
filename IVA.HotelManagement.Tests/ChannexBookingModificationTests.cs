using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexIntegrationTests
{
    [Fact]
    public async Task LatestSingleRoomModificationMovesTheSameBookingAndFeedReplayOnlyAcks()
    {
        await using var db = await DatabaseAsync();
        var connection = await db.ChannelConnections.SingleAsync();
        var target = await AddModificationTargetAsync(db);
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        using var cache = new TenantMemoryCache(memory, SingleTenantCompatibility.CreateContext());
        var service = new ChannexBookingService(db, new ChannexStagingClient(http), new EphemeralDataProtectionProvider(), cache);
        await service.ReceiveAsync(connection.Id, Booking(), Options(), default);
        var reservation = await db.Reservations.SingleAsync();
        var originalId = reservation.Id;
        var originalExternalId = reservation.ExternalId;
        reservation.Notes = "Operator note";
        await db.SaveChangesAsync();
        var historyBefore = await db.ReservationChanges.CountAsync();
        var jobsBefore = await db.ChannelSyncOutbox.CountAsync();
        var oldCacheKey = $"public_room_calendar_{reservation.RoomId}_2026_10";
        var newCacheKey = $"public_room_calendar_{target.Id}_2027_2";
        cache.Set(oldCacheKey, "old");
        cache.Set(newCacheKey, "new");

        var modified = Modification();
        handler.LatestBooking = modified;
        handler.Pending = modified;
        await service.PollAsync(connection, Options(), default);

        AssertMoved(await db.Reservations.SingleAsync(), originalId, target.Id);
        Assert.Equal(originalExternalId, reservation.ExternalId);
        Assert.Equal("Operator note", reservation.Notes);
        Assert.Equal("Test Guest", reservation.GuestName);
        Assert.Null(cache.Get(oldCacheKey));
        Assert.Null(cache.Get(newCacheKey));
        Assert.Equal(jobsBefore + 1, await db.ChannelSyncOutbox.CountAsync());
        var changes = await db.ReservationChanges.OrderBy(c => c.Id).Skip(historyBefore).ToListAsync();
        Assert.Equal(new[] { ReservationChangeFields.Room, ReservationChangeFields.CheckIn, ReservationChangeFields.CheckOut,
            ReservationChangeFields.Adults, ReservationChangeFields.TotalPrice }.Order(), changes.Select(c => c.Field).Order());
        Assert.All(changes, c => Assert.Equal("Channex", c.Actor));
        var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.ExternalRevisionId == modified.RevisionId);
        Assert.Equal(originalId, revision.ReservationId);
        Assert.False(revision.RequiresReview);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.Empty(await db.PaymentEntries.ToListAsync());
        Assert.Empty(await db.Payments.ToListAsync());

        // An older revision newly imported from history must not undo the latest move.
        var old = modified with { RevisionId = Guid.NewGuid().ToString(), Rooms = Booking().Rooms };
        await service.ReceiveAsync(connection.Id, old, Options(), default);
        AssertMoved(await db.Reservations.SingleAsync(), originalId, target.Id);
        Assert.Equal(2, handler.BookingReads);

        handler.Pending = modified;
        await service.PollAsync(connection, Options(), default);
        AssertMoved(await db.Reservations.SingleAsync(), originalId, target.Id);
        Assert.Equal(2, handler.BookingReads);
        Assert.Equal(4, handler.Acknowledgements);
        Assert.Equal(jobsBefore + 1, await db.ChannelSyncOutbox.CountAsync());
        Assert.Equal(historyBefore + changes.Count, await db.ReservationChanges.CountAsync());
    }

    [Theory]
    [InlineData("occupied", "müsait oda")]
    [InlineData("blocked", "müsait oda")]
    [InlineData("checked-in", "Rezervasyon durumu")]
    [InlineData("checked-out", "Rezervasyon durumu")]
    [InlineData("paid", "tahsilat")]
    [InlineData("pending-payment", "ödeme işlemi")]
    [InlineData("prepayment", "ön ödeme")]
    [InlineData("wrong-plan", "aktif eşleme")]
    [InlineData("currency", "para birimi")]
    public async Task IneligibleModificationIsAcknowledgedForReviewWithoutChangingTheStay(string reason, string expectedIssue)
    {
        await using var db = await DatabaseAsync();
        var target = await AddModificationTargetAsync(db);
        using var handler = new ResentRevisionFeedHandler();
        using var http = new HttpClient(handler);
        var service = Service(db, http);
        await service.ReceiveAsync(1, Booking(), Options(), default);
        var reservation = await db.Reservations.SingleAsync();
        var modified = Modification();
        switch (reason)
        {
            case "occupied":
                db.Reservations.Add(new Reservation { RoomId = target.Id, GuestName = "Existing",
                    CheckInDate = new(2027, 2, 18), CheckOutDate = new(2027, 2, 20), Status = ReservationStatus.Confirmed });
                break;
            case "blocked":
                db.BlockedDates.Add(new BlockedDate { RoomId = target.Id, StartDate = new(2027, 2, 18), EndDate = new(2027, 2, 20) });
                break;
            case "checked-in":
                reservation.Status = ReservationStatus.CheckedIn;
                break;
            case "checked-out":
                reservation.Status = ReservationStatus.CheckedOut;
                break;
            case "paid":
                reservation.PaidAmount = 20m;
                break;
            case "pending-payment":
                db.Payments.Add(new Payment { ReservationId = reservation.Id, Amount = 230m, Status = "Pending" });
                break;
            case "prepayment":
                reservation.PrepaymentAmount = 60m;
                break;
            case "wrong-plan":
                modified = modified with { Rooms = [modified.Rooms[0] with { RatePlanId = "unmapped" }] };
                break;
            case "currency":
                modified = modified with { Currency = "USD" };
                break;
        }
        await db.SaveChangesAsync();
        var jobs = await db.ChannelSyncOutbox.CountAsync();
        var history = await db.ReservationChanges.CountAsync();
        var status = reservation.Status;
        var paid = reservation.PaidAmount;
        handler.LatestBooking = modified;
        await service.ReceiveAsync(1, modified, Options(), default);

        Assert.Equal(1, reservation.RoomId);
        Assert.Equal(new DateTime(2026, 10, 1), reservation.CheckInDate);
        Assert.Equal(230m, reservation.TotalPrice);
        Assert.Equal(paid, reservation.PaidAmount);
        Assert.Equal(reason == "prepayment" ? 60m : 0m, (await db.Reservations.AsNoTracking().SingleAsync(r => r.Id == reservation.Id)).PrepaymentAmount);
        Assert.Equal(status, reservation.Status);
        Assert.Equal(jobs, await db.ChannelSyncOutbox.CountAsync());
        Assert.Equal(history, await db.ReservationChanges.CountAsync());
        var issue = Assert.Single(await db.ChannelSyncIssues.ToListAsync());
        Assert.Equal("booking_modification", issue.IssueType);
        Assert.Contains(expectedIssue, issue.Message);
        var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.ExternalRevisionId == modified.RevisionId);
        Assert.True(revision.RequiresReview);
        Assert.NotNull(revision.AcknowledgedAt);
        Assert.Equal(reservation.Id, revision.ReservationId);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ModificationRollsBackAndRetriesThenRespectsAConcurrentRoomAllocation()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var interceptor = new FailModificationSave();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres")
            .AddInterceptors(interceptor).Options;
        await using var platform = new ApplicationDbContext(options);
        var tenant = SingleTenantCompatibility.CreateContext();
        var protection = new EphemeralDataProtectionProvider();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        using var handler = new ResentRevisionFeedHandler { LatestBooking = Modification() };
        using var http = new HttpClient(handler);
        ChannexBookingService Bookings(ApplicationDbContext db) =>
            new(db, new ChannexStagingClient(http), protection, new TenantMemoryCache(memory, tenant));
        try
        {
            await platform.Database.MigrateAsync();
            await using var first = new ApplicationDbContext(options, tenant);
            first.Tenants.Add(new Tenant
            {
                Id = tenant.Tenant.Id, Slug = "auto-mod", Name = "Auto modification", IsActive = true,
                AllowedModulesJson = "[\"channel_channex\"]", ChannexWebhookEnabled = true, ChannexWebhookPropertyId = PropertyId
            });
            var room = new Room { RoomCode = "101", Name = "Original", Capacity = 2, BasePrice = 100m };
            var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test",
                    RoomTypes = [new ChannelRoomType { Code = "101", Title = "Original", ExternalRoomTypeId = RoomTypeId,
                        ExternalRatePlanId = "rate", Members = [new ChannelRoomTypeMember { Room = room, IsActive = true }] }] }] };
            first.ChannelConnections.Add(connection);
            await first.SaveChangesAsync();
            var target = await AddModificationTargetAsync(first);
            await Bookings(first).ReceiveAsync(connection.Id, Booking(), Options(), default);
            var reservationId = (await first.Reservations.SingleAsync()).Id;
            var jobs = await first.ChannelSyncOutbox.CountAsync();
            var history = await first.ReservationChanges.CountAsync();

            interceptor.Fail = true;
            await Bookings(first).ReceiveAsync(connection.Id, handler.LatestBooking!, Options(), default);
            Assert.Equal(1, interceptor.Failures);
            await using (var restarted = new ApplicationDbContext(options, tenant))
            {
                Assert.Equal(room.Id, (await restarted.Reservations.SingleAsync()).RoomId);
                Assert.Equal(jobs, await restarted.ChannelSyncOutbox.CountAsync());
                Assert.Equal(history, await restarted.ReservationChanges.CountAsync());
                var pending = await restarted.ChannelBookingRevisions.SingleAsync(r => r.Status == ChannelBookingRevisionStatus.Modified);
                Assert.NotNull(pending.AcknowledgedAt);
                Assert.Null(pending.ProcessedAt);
                interceptor.Fail = false;
                await Bookings(restarted).RetryAsync(pending.Id, Options(), default);
            }
            await using var verify = new ApplicationDbContext(options, tenant);
            AssertMoved(await verify.Reservations.SingleAsync(), reservationId, target.Id);
            Assert.Equal(jobs + 1, await verify.ChannelSyncOutbox.CountAsync());
            Assert.Equal(history + 5, await verify.ReservationChanges.CountAsync());
            Assert.NotNull((await verify.ChannelBookingRevisions.SingleAsync(r => r.Status == ChannelBookingRevisionStatus.Modified)).ProcessedAt);
            Assert.Equal(2, handler.Acknowledgements);

            await using var competing = new ApplicationDbContext(options, tenant);
            await using var allocation = await competing.Database.BeginTransactionAsync();
            await RoomAllocationLock.AcquireAsync(competing, new[] { room.Id });
            var next = Booking() with { RevisionId = Guid.NewGuid().ToString(), Status = "modified" };
            handler.LatestBooking = next;
            var latestRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            handler.OnBookingRead = () => latestRead.TrySetResult();
            var change = Bookings(verify).ReceiveAsync(connection.Id, next, Options(), default);
            await latestRead.Task.WaitAsync(TimeSpan.FromSeconds(15));
            competing.Reservations.Add(new Reservation { RoomId = room.Id, GuestName = "Concurrent reservation",
                CheckInDate = new(2026, 10, 1), CheckOutDate = new(2026, 10, 3), Status = ReservationStatus.Confirmed });
            await competing.SaveChangesAsync();
            await allocation.CommitAsync();
            await change.WaitAsync(TimeSpan.FromSeconds(15));
            AssertMoved(await verify.Reservations.AsNoTracking().SingleAsync(r => r.Id == reservationId), reservationId, target.Id);
            var conflict = await verify.ChannelBookingRevisions.SingleAsync(r => r.ExternalRevisionId == next.RevisionId);
            Assert.True(conflict.RequiresReview);
            Assert.NotNull(conflict.AcknowledgedAt);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static ChannexBookingData Modification() => Booking() with
    {
        RevisionId = Guid.NewGuid().ToString(), Status = "modified", Amount = 5500m,
        Rooms = [new(NewRoomTypeId, NewRateId, "2027-02-18", "2027-02-20", 5500m, 3, 0)]
    };

    private static async Task<Room> AddModificationTargetAsync(ApplicationDbContext db)
    {
        var target = new Room { RoomCode = "102", Name = "Target", Capacity = 3, BasePrice = 100m };
        var propertyId = await db.ChannelPropertyMappings.Select(p => p.Id).SingleAsync();
        db.ChannelRoomTypes.Add(new ChannelRoomType { ChannelPropertyMappingId = propertyId, Code = "102", Title = "Target",
            ExternalRoomTypeId = NewRoomTypeId, ExternalRatePlanId = NewRateId,
            Members = [new ChannelRoomTypeMember { Room = target, IsActive = true }] });
        await db.SaveChangesAsync();
        return target;
    }

    private static void AssertMoved(Reservation reservation, int reservationId, int roomId)
    {
        Assert.Equal(reservationId, reservation.Id);
        Assert.Equal(roomId, reservation.RoomId);
        Assert.Equal(new DateTime(2027, 2, 18), reservation.CheckInDate);
        Assert.Equal(new DateTime(2027, 2, 20), reservation.CheckOutDate);
        Assert.Equal(3, reservation.GuestCount);
        Assert.Equal(5500m, reservation.TotalPrice);
        Assert.Equal(0m, reservation.PaidAmount);
        Assert.Equal("TRY", reservation.Currency);
    }

    private sealed class FailModificationSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }
        public int Failures { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Fail && eventData.Context!.ChangeTracker.Entries<Reservation>().Any(e => e.Entity.TotalPrice == 5500m))
            {
                Failures++;
                throw new InvalidOperationException("Injected failure after saving inside the revision transaction.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
