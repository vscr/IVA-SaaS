using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class Phase4DNotificationTests
{
    private static ITenantContext Tenant(Guid? id = null) => new TestTenant(id ?? Guid.NewGuid());

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class FakeNotifier : IReservationNotificationService
    {
        public int NewCount;
        public int GroupCount;
        public int CheckInCount;
        public bool Throw;

        public Task NotifyNewReservationAsync(int reservationId, string? guestLang = null, bool isUpdate = false)
        { if (Throw) throw new InvalidOperationException("smtp down"); NewCount++; return Task.CompletedTask; }

        public Task NotifyGroupReservationAsync(List<int> reservationIds, string? guestLang = null, bool isUpdate = false)
        { if (Throw) throw new InvalidOperationException("smtp down"); GroupCount++; return Task.CompletedTask; }

        public Task SendCheckInRemindersAsync()
        { if (Throw) throw new InvalidOperationException("smtp down"); CheckInCount++; return Task.CompletedTask; }

        public Task NotifyStatusChangedAsync(int reservationId, string oldStatus, string newStatus, string? guestLang = null) => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int reservationId, string source, bool isCancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string roomCode, string roomName, DateTime checkIn, DateTime checkOut, string addReservationUrl) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string adminEmail, string agencyName, string roomName, DateTime checkIn, DateTime checkOut, string guestName, int guestCount, bool breakfastIncluded, int reservationId, bool autoConfirmed = false) => Task.CompletedTask;
    }

    private static DbContextOptions<ApplicationDbContext> InMemory()
        => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public void UnknownTimeZoneFallsBackToDefaultAndNowInIsConsistent()
    {
        var def = TenantTimeZone.Resolve("Europe/Istanbul");
        Assert.NotNull(def);
        // An invalid id falls back to the platform default rather than crashing a background job.
        Assert.Equal(def, TenantTimeZone.Resolve("Totally/Invalid"));
        // NowIn uses the resolved zone (computed here and inside NowIn within the same moment).
        var expected = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, def);
        var actual = TenantTimeZone.NowIn("Europe/Istanbul");
        Assert.True((actual - expected).Duration() < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task EnqueueStampsTenantAndProcessorDeliversAndCompletes()
    {
        var options = InMemory();
        var tenant = Tenant();
        await using var db = new ApplicationDbContext(options, tenant);

        new NotificationOutboxService(db).Enqueue(NotificationOutboxKind.NewReservation, "conf:1",
            new NewReservationPayload(42, null, false));
        await db.SaveChangesAsync();

        var queued = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(tenant.Tenant.Id, queued.TenantId);
        Assert.Equal(NotificationOutboxStatus.Pending, queued.Status);

        var notifier = new FakeNotifier();
        var delivered = await new NotificationOutboxProcessor(db, notifier, new NotificationDeliveryContext()).ProcessDueAsync(default);

        Assert.Equal(1, delivered);
        Assert.Equal(1, notifier.NewCount);
        var done = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(NotificationOutboxStatus.Completed, done.Status);
        Assert.NotNull(done.CompletedAt);
    }

    [Fact]
    public async Task FailedDeliveryRetriesWithBackoffThenFailsAfterMaxAttempts()
    {
        var options = InMemory();
        var tenant = Tenant();
        await using var db = new ApplicationDbContext(options, tenant);
        var notifier = new FakeNotifier { Throw = true };
        var processor = new NotificationOutboxProcessor(db, notifier, new NotificationDeliveryContext());

        new NotificationOutboxService(db).Enqueue(NotificationOutboxKind.NewReservation, "retry", new NewReservationPayload(1, null, false));
        await db.SaveChangesAsync();

        await processor.ProcessDueAsync(default);
        var afterFirst = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(NotificationOutboxStatus.Pending, afterFirst.Status);
        Assert.Equal(1, afterFirst.AttemptCount);
        Assert.True(afterFirst.AvailableAt > DateTime.UtcNow); // rescheduled into the future

        // Jump to the final attempt: due now, one attempt left.
        afterFirst.AttemptCount = NotificationOutboxProcessor.MaxAttempts - 1;
        afterFirst.AvailableAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        await processor.ProcessDueAsync(default);
        var failed = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(NotificationOutboxStatus.Failed, failed.Status);
        Assert.Equal(NotificationOutboxProcessor.MaxAttempts, failed.AttemptCount);
    }

    [Fact]
    public async Task ProcessorOnlySeesItsOwnTenantsQueue()
    {
        var options = InMemory();
        var a = Tenant();
        var b = Tenant();
        await using var dbA = new ApplicationDbContext(options, a);
        await using var dbB = new ApplicationDbContext(options, b);

        new NotificationOutboxService(dbA).Enqueue(NotificationOutboxKind.CheckInReminders, "checkin:2026-10-01");
        await dbA.SaveChangesAsync();

        var notifierB = new FakeNotifier();
        var deliveredForB = await new NotificationOutboxProcessor(dbB, notifierB, new NotificationDeliveryContext()).ProcessDueAsync(default);
        Assert.Equal(0, deliveredForB);
        Assert.Equal(0, notifierB.CheckInCount);

        var notifierA = new FakeNotifier();
        var deliveredForA = await new NotificationOutboxProcessor(dbA, notifierA, new NotificationDeliveryContext()).ProcessDueAsync(default);
        Assert.Equal(1, deliveredForA);
        Assert.Equal(1, notifierA.CheckInCount);
    }
}
