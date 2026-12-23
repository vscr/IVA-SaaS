using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImageMagick;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Bounded local integration load, not a production/HTTP booking capacity certification.
public sealed class TenTenantMixedLoadTests
{
    private sealed record Hotel(Guid Id, string Host, int Room, string Photo);
    private sealed record Timing(string Operation, double Milliseconds);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TenHotelsBookRenderAndRecoverQueuesWhenTwoWorkersAreDisrupted()
    {
        await using var host = await IsolatedSaasHost.StartAsync(jobConcurrency: 2, jobTimeoutSeconds: 2);
        var hotels = new List<Hotel>();
        for (var n = 0; n < 10; n++)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
                $"load-{n:D2}", $"Synthetic {n:D2}", $"load-{n:D2}@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
            var catalog = sp.GetRequiredService<TenantCatalogService>();
            var domain = await catalog.AddDomainAsync(result.Tenant.Id, $"load-{n:D2}.localhost");
            await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
            await catalog.SetActiveAsync(result.Tenant.Id, true);
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var room = new Room { Name = "Synthetic 101", RoomCode = "101", Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true };
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
            for (var i = 0; i < 3; i++)
                await sp.GetRequiredService<NotificationOutboxService>().EnqueueAndSaveAsync(
                    NotificationOutboxKind.CheckInReminders, $"synthetic:{i}", new CheckInReminderPayload(DateOnly.FromDateTime(DateTime.Today)), default);
            var folder = Path.Combine(host.UploadsPath, "tenants", result.Tenant.Id.ToString("N"), "rooms");
            Directory.CreateDirectory(folder);
            using (var image = new MagickImage(MagickColors.Blue, 1200, 800))
                image.Write(Path.Combine(folder, "synthetic.png"), MagickFormat.Png);
            hotels.Add(new(result.Tenant.Id, domain.Host, room.Id, $"/uploads/tenants/{result.Tenant.Id:N}/rooms/synthetic.png"));
        }

        // Pick the first two by the dispatcher's ordering: a slow first tenant and a failing second one.
        hotels = hotels.OrderBy(h => h.Id).ToList();
        var slow = hotels[0].Id;
        var failing = hotels[1].Id;
        var healthyCompletedBeforeSlowRelease = new ConcurrentBag<Guid>();
        var timings = new ConcurrentBag<Timing>();
        var failures = new ConcurrentBag<string>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var sampling = new CancellationTokenSource();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = host.Services.GetRequiredService<TenantJobDispatcher>();
        var images = host.Services.GetRequiredService<ImageVariantService>();
        using var process = Process.GetCurrentProcess();
        var initialCpu = process.TotalProcessorTime;
        var peakWorkingSet = process.WorkingSet64;
        var peakQueue = 30;
        double oldestQueueSeconds = 0;
        long databaseBytes = 0;
        var peakConnections = 0;
        var peakLockWaiters = 0;
        var slowDone = 0;
        var startedAt = DateTime.UtcNow;
        var watch = Stopwatch.StartNew();
        var sampler = Task.Run(async () =>
        {
            while (!sampling.IsCancellationRequested)
            {
                process.Refresh();
                peakWorkingSet = Math.Max(peakWorkingSet, process.WorkingSet64);
                var queue = await QueueAsync(host);
                peakQueue = Math.Max(peakQueue, queue.Pending);
                oldestQueueSeconds = Math.Max(oldestQueueSeconds, queue.OldestSeconds);
                await using var scope = host.Services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Database.OpenConnectionAsync();
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT pg_database_size(current_database()), count(*), count(*) FILTER (WHERE wait_event_type = 'Lock') FROM pg_stat_activity WHERE datname = current_database()";
                await using var reader = await command.ExecuteReaderAsync();
                await reader.ReadAsync();
                databaseBytes = Math.Max(databaseBytes, reader.GetInt64(0));
                peakConnections = Math.Max(peakConnections, checked((int)reader.GetInt64(1)));
                peakLockWaiters = Math.Max(peakLockWaiters, checked((int)reader.GetInt64(2)));
                try { await Task.Delay(100, sampling.Token); }
                catch (OperationCanceledException) when (sampling.IsCancellationRequested) { break; }
            }
        });

        async Task Measure(string operation, Func<Task> action)
        {
            await gate.Task;
            var timer = Stopwatch.StartNew();
            try { await action(); }
            catch (Exception ex) { failures.Add(operation + ":" + ex.GetType().Name); throw; }
            finally { timings.Add(new(operation, timer.Elapsed.TotalMilliseconds)); }
        }

        var work = new List<Task>();
        foreach (var hotel in hotels)
        {
            for (var i = 0; i < 6; i++)
            {
                var day = i;
                work.Add(Measure("reservation-service", async () =>
                {
                    await using var scope = host.Services.CreateAsyncScope();
                    var sp = scope.ServiceProvider;
                    await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id, deadline.Token);
                    var db = sp.GetRequiredService<ApplicationDbContext>();
                    var booking = await sp.GetRequiredService<IReservationService>().CreateReservationAsync(new ReservationCreateDto
                    {
                        RoomId = hotel.Room, GuestName = "Synthetic Guest", GuestEmail = "guest@example.test", GuestPhone = "5550000000",
                        GuestCount = 2, CheckInDate = DateTime.Today.AddDays(100 + day * 3), CheckOutDate = DateTime.Today.AddDays(102 + day * 3)
                    });
                    Assert.True(booking.Success, booking.Error);
                    await sp.GetRequiredService<NotificationOutboxService>().EnqueueAndSaveAsync(NotificationOutboxKind.CheckInReminders,
                        $"synthetic-booking:{day}", new CheckInReminderPayload(DateOnly.FromDateTime(DateTime.Today)), deadline.Token);
                    var cache = sp.GetRequiredService<TenantMemoryCache>();
                    cache.Set("load-marker", hotel.Id);
                    Assert.Equal(hotel.Id, cache.Get<Guid>("load-marker"));
                    Assert.Null(await db.Rooms.FindAsync(hotels.First(h => h.Id != hotel.Id).Room));
                }));
            }
            foreach (var width in new[] { 240, 480, 768 })
                work.Add(Measure("image-variant", () => Task.Run(async () =>
                {
                    Assert.NotNull(await images.GetOrCreateAsync(hotel.Photo, hotel.Id, true, width, 180, deadline.Token));
                    Assert.Null(await images.GetOrCreateAsync(hotel.Photo, hotels.First(h => h.Id != hotel.Id).Id, true, width, 180, deadline.Token));
                }, deadline.Token)));
            work.Add(Measure("http-health", async () =>
            {
                using var client = host.Client(hotel.Host);
                await IsolatedSaasHost.PageAsync(client, "/health");
            }));
        }
        work.Add(Measure("disrupted-worker-cycle", () => dispatcher.RunAsync("synthetic-load", async (sp, ct) =>
        {
            var id = sp.GetRequiredService<ITenantContext>().Tenant.Id;
            if (id == slow)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                finally { Interlocked.Exchange(ref slowDone, 1); }
            }
            if (id == failing) throw new InvalidOperationException("Synthetic failure");
            await ProcessAsync(sp, ct);
            if (Volatile.Read(ref slowDone) == 0) healthyCompletedBeforeSlowRelease.Add(id);
        }, deadline.Token)));
        gate.SetResult();
        try { await Task.WhenAll(work).WaitAsync(deadline.Token); }
        finally { sampling.Cancel(); await sampler; }
        watch.Stop();
        process.Refresh();
        var cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
        var afterDisruption = await QueueAsync(host);
        var recoveryTimer = Stopwatch.StartNew();
        await dispatcher.RunAsync("synthetic-load", ProcessAsync, deadline.Token);
        recoveryTimer.Stop();
        var recovered = await QueueAsync(host);

        Assert.Empty(failures);
        Assert.NotEmpty(healthyCompletedBeforeSlowRelease);
        Assert.True(afterDisruption.Pending >= 6); // at least the three initial items in each disrupted hotel
        Assert.Equal(0, recovered.Pending);
        Assert.Equal(0, recovered.Failed);
        foreach (var hotel in hotels)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(6, await db.Reservations.CountAsync());
            Assert.Equal(12000m, await db.Reservations.SumAsync(r => r.TotalPrice));
            Assert.Equal(0m, await db.Reservations.SumAsync(r => r.PaidAmount));
            Assert.Empty(await db.PaymentEntries.ToListAsync());
            Assert.Equal(9, await db.NotificationOutbox.CountAsync(x => x.Status == NotificationOutboxStatus.Completed));
        }
        var report = new
        {
            startedAtUtc = startedAt, tenantCount = 10, bookings = 60, imageVariants = 30, httpHealth = 10,
            scope = "Local service bookings + native image variants + real HTTP health + real PostgreSQL job locks/outbox. Synthetic notifier; no external providers. Not HTTP booking or production capacity acceptance.",
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            logicalProcessors = Environment.ProcessorCount, jobConcurrency = 2, tenantTimeoutSeconds = 2,
            workloadMilliseconds = watch.Elapsed.TotalMilliseconds, cpuMilliseconds = cpu,
            cpuPercentOfMachine = cpu / watch.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100,
            sampledPeakWorkingSetBytes = peakWorkingSet, databaseBytes, sampledPeakDatabaseConnections = peakConnections,
            sampledPeakDatabaseLockWaiters = peakLockWaiters, sampleIntervalMilliseconds = 100,
            peakQueue, oldestQueueSeconds, afterDisruption, recoveryMilliseconds = recoveryTimer.Elapsed.TotalMilliseconds,
            recovered, healthyTenantsFinishedBeforeSlowRelease = healthyCompletedBeforeSlowRelease.Count,
            unexpectedFailures = failures.Count, reservationTotal = 120000m, collectedTotal = 0m,
            timings = timings.GroupBy(t => t.Operation).Select(g =>
            {
                var sorted = g.Select(t => t.Milliseconds).Order().ToArray();
                return new { operation = g.Key, count = sorted.Length, p50 = Percentile(sorted, .5), p95 = Percentile(sorted, .95), max = sorted[^1] };
            }).OrderBy(t => t.operation).ToArray()
        };
        var output = Path.Combine(IsolatedSaasHost.FindRepository(), "tmp", "saas-readiness", "ten-tenant");
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(Path.Combine(output, "latest.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        // Generous local regression bounds, not a customer SLO. Timing data remains in the report.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60));
        Assert.True(recoveryTimer.Elapsed < TimeSpan.FromSeconds(30));
    }

    private static double Percentile(double[] sorted, double percentile) => sorted[Math.Max(0, (int)Math.Ceiling(sorted.Length * percentile) - 1)];

    private sealed record QueueState(int Pending, int Failed, double OldestSeconds);
    private static async Task<QueueState> QueueAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var pending = db.NotificationOutbox.IgnoreQueryFilters().Where(x => x.Status == NotificationOutboxStatus.Pending);
        var count = await pending.CountAsync();
        var oldest = await pending.MinAsync(x => (DateTime?)x.CreatedAt);
        return new(count, await db.NotificationOutbox.IgnoreQueryFilters().CountAsync(x => x.Status == NotificationOutboxStatus.Failed),
            oldest.HasValue ? Math.Max(0, (DateTime.UtcNow - oldest.Value).TotalSeconds) : 0);
    }

    private static Task ProcessAsync(IServiceProvider services, CancellationToken ct) =>
        new NotificationOutboxProcessor(services.GetRequiredService<ApplicationDbContext>(), new SyntheticNotifier(), new NotificationDeliveryContext()).ProcessDueAsync(ct);

    private sealed class SyntheticNotifier : IReservationNotificationService
    {
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) => Task.CompletedTask;
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int id, string source, bool isCancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string name, DateTime start, DateTime end, string url) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int count, bool breakfast, int id, bool autoConfirmed = false) => Task.CompletedTask;
    }
}
