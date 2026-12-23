extern alias WebHost;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageMagick;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenTenantHttpSoakTests
{
    private const int Rounds = 9;
    private const int IntervalSeconds = 15;
    private sealed record Hotel(int Index, Guid Id, string Host, int Room, int Historical, int Rooms);
    private sealed record Timing(string Operation, int Hotel, int Round, double Milliseconds);
    private sealed record Sample(int Pending, double OldestSeconds, long DatabaseBytes, int Connections, int LockWaiters, long WorkingSet);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TenHotelsHandlePacedHttpBookingsAndRecoverPendingJobsAfterHostRecreation()
    {
        await using var host = await IsolatedSaasHost.StartAsync(jobConcurrency: 2, jobTimeoutSeconds: 2, persistentKeys: true);
        var hotels = new List<Hotel>();
        for (var i = 0; i < 10; i++) hotels.Add(await SeedAsync(host, i));
        var cookies = hotels.Select(_ => new CookieContainer()).ToArray();
        var clients = hotels.Select(h => Client(host, h, cookies[h.Index])).ToArray();
        var forms = new Dictionary<string, string>[10];
        var timings = new ConcurrentBag<Timing>();
        var delivered = new ConcurrentDictionary<Guid, int>();
        var healthyBeforeRelease = new ConcurrentBag<int>();
        var samples = new ConcurrentBag<Sample>();
        var inFlight = 0;
        var peakInFlight = 0;
        var lockReleased = 0;
        var injectedJobFailures = 0;
        var slow = hotels[0];
        var failing = hotels[1];
        var dispatcher = host.Services.GetRequiredService<TenantJobDispatcher>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        try
        {
            for (var i = 0; i < 10; i++) forms[i] = await FormAsync(clients[i]);
            using var process = Process.GetCurrentProcess();
            var cpuBefore = process.TotalProcessorTime;
            var startedAt = DateTime.UtcNow;
            var watch = Stopwatch.StartNew();
            using var sampling = new CancellationTokenSource();
            var sampler = Task.Run(async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    samples.Add(await SampleAsync(host, process));
                    try { await Task.Delay(250, sampling.Token); }
                    catch (OperationCanceledException) when (sampling.IsCancellationRequested) { break; }
                }
            });

            async Task Measure(string operation, Hotel hotel, int round, Func<Task> action)
            {
                var current = Interlocked.Increment(ref inFlight);
                int previous;
                do { previous = Volatile.Read(ref peakInFlight); }
                while (current > previous && Interlocked.CompareExchange(ref peakInFlight, current, previous) != previous);
                var timer = Stopwatch.StartNew();
                try { await action(); }
                finally
                {
                    timings.Add(new(operation, hotel.Index, round, timer.Elapsed.TotalMilliseconds));
                    Interlocked.Decrement(ref inFlight);
                }
            }

            async Task Wave(Hotel hotel, int round)
            {
                var client = clients[hotel.Index];
                await Task.WhenAll(
                    Measure("booking-post", hotel, round, async () =>
                    {
                        var form = new Dictionary<string, string>(forms[hotel.Index])
                        {
                            ["RoomId"] = hotel.Room.ToString(),
                            ["CheckInDate"] = DateTime.Today.AddDays(100 + round * 2).ToString("yyyy-MM-dd"),
                            ["CheckOutDate"] = DateTime.Today.AddDays(101 + round * 2).ToString("yyyy-MM-dd"),
                            ["GuestName"] = "Synthetic Guest", ["GuestPhone"] = "5550000000",
                            ["GuestEmail"] = "guest@example.test", ["GuestCount"] = "2", ["PaymentMethod"] = "BankTransfer",
                            ["AcceptTerms"] = "true", ["ExpectedTotal"] = "1000", ["ClientRequestId"] = Guid.NewGuid().ToString("N")
                        };
                        using var response = await client.PostAsync("/Reservation/Create", new FormUrlEncodedContent(form), ct);
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                        Assert.True(json.RootElement.GetProperty("success").GetBoolean(), "Unexpected HTTP booking rejection.");
                        if (round == 0 && hotel != slow && Volatile.Read(ref lockReleased) == 0)
                            healthyBeforeRelease.Add(hotel.Index);
                    }),
                    Measure("image-http-cold", hotel, round, async () =>
                    {
                        using var response = await client.GetAsync(ImageUrl(hotel, round), ct);
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
                        using var image = new MagickImage(await response.Content.ReadAsByteArrayAsync(ct));
                        Assert.Equal(480u, image.Width); Assert.Equal(320u, image.Height);
                    }),
                    Measure("health-http", hotel, round, async () =>
                    {
                        using var response = await client.GetAsync("/health", ct);
                        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                    }));
                // Independent synthetic reminder production, outside HTTP latency measurement; not atomic with booking.
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id, ct);
                Assert.True(await scope.ServiceProvider.GetRequiredService<NotificationOutboxService>().EnqueueAndSaveAsync(
                    NotificationOutboxKind.CheckInReminders, $"http-soak:{round}",
                    new CheckInReminderPayload(DateOnly.FromDateTime(DateTime.Today)), ct));
            }

            try
            {
                for (var round = 0; round < Rounds; round++)
                {
                    var pause = TimeSpan.FromSeconds(round * IntervalSeconds) - watch.Elapsed;
                    if (pause > TimeSpan.Zero) await Task.Delay(pause, ct);
                    if (round == 0)
                    {
                        await using var lockScope = host.Services.CreateAsyncScope();
                        await lockScope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(slow.Id, ct);
                        var db = lockScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                        await using var transaction = await db.Database.BeginTransactionAsync(ct);
                        await RoomAllocationLock.AcquireAsync(db, [slow.Room], ct);
                        var wave = hotels.Select(h => Wave(h, round)).ToArray();
                        try
                        {
                            await Task.WhenAll(wave.Skip(1)).WaitAsync(TimeSpan.FromSeconds(20), ct);
                            // Observe an actual PostgreSQL wait, not just a delayed task/synthetic HTTP handler.
                            var observation = Stopwatch.StartNew();
                            while (!samples.Any(s => s.LockWaiters > 0) && observation.Elapsed < TimeSpan.FromSeconds(5))
                                await Task.Delay(100, ct);
                            Assert.Contains(samples, s => s.LockWaiters > 0);
                            Assert.False(wave[0].IsCompleted);
                            Assert.Equal(9, healthyBeforeRelease.Distinct().Count());
                            var hold = TimeSpan.FromSeconds(5) - watch.Elapsed;
                            if (hold > TimeSpan.Zero) await Task.Delay(hold, ct);
                        }
                        finally
                        {
                            await transaction.RollbackAsync(CancellationToken.None);
                            Interlocked.Exchange(ref lockReleased, 1);
                        }
                        await Task.WhenAll(wave).WaitAsync(ct);
                    }
                    else await Task.WhenAll(hotels.Select(h => Wave(h, round))).WaitAsync(ct);
                    await dispatcher.RunAsync("http-soak-notifications", async (sp, token) =>
                    {
                        if (sp.GetRequiredService<ITenantContext>().Tenant.Id == failing.Id)
                        {
                            Interlocked.Increment(ref injectedJobFailures);
                            throw new InvalidOperationException("Synthetic job failure before delivery");
                        }
                        await ProcessAsync(sp, delivered, token);
                    }, ct);
                    samples.Add(await SampleAsync(host, process));
                }
            }
            finally { sampling.Cancel(); await sampler; }
            watch.Stop();
            var cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
            var beforeRecreation = await QueueAsync(host);
            Assert.Equal(Rounds, beforeRecreation.Pending);
            Assert.Equal(Rounds * 9, beforeRecreation.Completed);
            Assert.Equal(0, beforeRecreation.Failed);
            Assert.Equal(Rounds, injectedJobFailures);
            Assert.False(delivered.ContainsKey(failing.Id));
            Assert.All(hotels.Where(h => h != failing), h => Assert.Equal(Rounds, delivered[h.Id]));
            Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(120));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(180)); // local regression ceiling, not a production SLO
            await AuditAsync(host, hotels, Rounds, ct);

            // The new host must load the cookie and tenant ciphertext from persistent test keys.
            await IsolatedSaasHost.LoginAsync(clients[0], "http-soak-0@example.test");
            await IsolatedSaasHost.PageAsync(clients[0], "/Admin/Dashboard");
            var persistedKeyCount = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(host.UploadsPath)!, "keys"), "key-*.xml").Length;
            Assert.True(persistedKeyCount > 0);
            var databaseBefore = await DatabaseDigestAsync(host);
            var uploadsBefore = UploadDigest(host);
            foreach (var client in clients) client.Dispose();
            var recreation = Stopwatch.StartNew();
            await host.RestartAsync(jobConcurrency: 2, jobTimeoutSeconds: 2);
            recreation.Stop();
            Assert.Equal(databaseBefore, await DatabaseDigestAsync(host));
            Assert.Equal(uploadsBefore, UploadDigest(host));
            var queueAfterRecreation = await QueueAsync(host);
            Assert.Equal(beforeRecreation with { OldestSeconds = 0 }, queueAfterRecreation with { OldestSeconds = 0 });
            clients = hotels.Select(h => Client(host, h, cookies[h.Index])).ToArray();
            await IsolatedSaasHost.PageAsync(clients[0], "/Admin/Dashboard");
            await using (var scope = host.Services.CreateAsyncScope())
            {
                var sp = scope.ServiceProvider;
                await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(slow.Id, ct);
                var value = await sp.GetRequiredService<ISiteSettingService>().GetValueAsync("http_soak_protected_value");
                Assert.Equal("synthetic persistent value", sp.GetRequiredService<ISensitiveDataProtector>().Unprotect("http-soak", value!));
            }
            for (var i = 0; i < 10; i++) forms[i] = await FormAsync(clients[i]);
            await Task.WhenAll(hotels.Select(h => Wave(h, Rounds))).WaitAsync(ct); // continued HTTP writes after recreation
            var recovery = Stopwatch.StartNew();
            await host.Services.GetRequiredService<TenantJobDispatcher>().RunAsync("http-soak-notifications",
                (sp, token) => ProcessAsync(sp, delivered, token), ct);
            recovery.Stop();
            var recovered = await QueueAsync(host);
            Assert.Equal(0, recovered.Pending); Assert.Equal(0, recovered.Failed); Assert.Equal(100, recovered.Completed);
            Assert.All(hotels, h => Assert.Equal(10, delivered[h.Id]));
            await AuditAsync(host, hotels, Rounds + 1, ct);
            Assert.True(recovery.Elapsed < TimeSpan.FromSeconds(30));

            var report = new
            {
                format = "iva-saas-ten-tenant-http-soak-v1", measuredAtUtc = DateTime.UtcNow, startedAtUtc = startedAt,
                scope = "Paced local HTTP booking POSTs with real CSRF/rate limiting, cold HTTP image variants, health, PostgreSQL allocation lock and durable synthetic reminder jobs; graceful application-host recreation in the SAME OS process. No database/server/process crash or external provider acceptance.",
                tenantCount = 10, roundsBeforeRecreation = Rounds, intervalSeconds = IntervalSeconds,
                httpBookingsBeforeRecreation = Rounds * 10, httpBookingsAfterRecreation = 10,
                httpImageVariants = 100, httpHealth = 100, syntheticForwardedClientAddresses = 10,
                clientAddressMethod = "One documentation-range IP per hotel, forwarded by the test's trusted loopback proxy. Unchanged production rate policies; 5 booking POSTs/IP/minute.",
                runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
                logicalProcessors = Environment.ProcessorCount, postgres = "local shared PostgreSQL; fresh disposable database",
                dataset = hotels.Select(h => new { tenantIndex = h.Index, roomCount = h.Rooms, historicalBookings = h.Historical }).ToArray(),
                poolMaximum = 50, jobConcurrency = 2, tenantJobTimeoutSeconds = 2,
                workloadMilliseconds = watch.Elapsed.TotalMilliseconds, cpuMilliseconds = cpu,
                cpuPercentOfMachine = cpu / watch.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100,
                peakInFlightHttpOperations = peakInFlight, sampleIntervalMilliseconds = 250, sampleCount = samples.Count,
                sampledPeakWorkingSetBytes = samples.Max(s => s.WorkingSet), sampledPeakDatabaseBytes = samples.Max(s => s.DatabaseBytes),
                sampledPeakDatabaseConnections = samples.Max(s => s.Connections), sampledPeakLockWaiters = samples.Max(s => s.LockWaiters),
                peakPendingQueue = samples.Max(s => s.Pending), oldestQueueSeconds = samples.Max(s => s.OldestSeconds),
                healthyTenantsFinishedBeforeAllocationLockRelease = healthyBeforeRelease.Distinct().Count(),
                blockedFirstBookingMilliseconds = timings.Single(t => t.Operation == "booking-post" && t.Hotel == 0 && t.Round == 0).Milliseconds,
                beforeRecreation, recreationMilliseconds = recreation.Elapsed.TotalMilliseconds,
                allPublicTableDigestsUnchangedOnRecreation = true, allUploadHashesUnchangedOnRecreation = true,
                persistedTestKeyCount = persistedKeyCount, injectedJobFailures,
                existingOwnerCookieAndTenantCiphertextSurvived = true, recoveryMilliseconds = recovery.Elapsed.TotalMilliseconds, recovered,
                newReservationTotalTry = 100000m, historicalReservationTotalTry = 500000m, collectedTotal = 0m,
                expectedHttpFailures = 0, unexpectedHttpFailures = 0,
                timings = timings.GroupBy(t => new { t.Operation, phase = t.Round < Rounds ? "paced-load" : "after-recreation" }).Select(g =>
                {
                    var ordered = g.Select(t => t.Milliseconds).Order().ToArray();
                    return new { operation = g.Key.Operation, g.Key.phase, count = ordered.Length,
                        p50 = Percentile(ordered, .5), p95 = Percentile(ordered, .95), max = ordered[^1] };
                }).OrderBy(x => x.phase).ThenBy(x => x.operation).ToArray(),
                productionAccepted = false, deployed = false, realProviderAccepted = false, processCrashTested = false,
                databaseOutageTested = false, productionTenTenantCapacityAccepted = false
            };
            var folder = Path.Combine(IsolatedSaasHost.FindRepository(), "tmp", "saas-readiness", "http-soak");
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "latest.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), ct);
        }
        finally { foreach (var client in clients) client.Dispose(); }
    }

    private static HttpClient Client(IsolatedSaasHost host, Hotel hotel, CookieContainer cookies)
    {
        var client = host.Client(hotel.Host, cookies);
        client.DefaultRequestHeaders.Add("X-Forwarded-For", $"192.0.2.{hotel.Index + 1}");
        return client;
    }

    private static string ImageUrl(Hotel hotel, int round) => "/media/image?path="
        + Uri.EscapeDataString($"/uploads/tenants/{hotel.Id:N}/rooms/round-{round}.png") + "&width=480&height=320";

    private static async Task<Dictionary<string, string>> FormAsync(HttpClient client)
    {
        var page = await IsolatedSaasHost.PageAsync(client, "/Reservation/Create");
        return new() { ["__RequestVerificationToken"] = IsolatedSaasHost.Input(page, "__RequestVerificationToken"),
            ["TermsVersion"] = IsolatedSaasHost.Input(page, "TermsVersion") };
    }

    private static async Task<Hotel> SeedAsync(IsolatedSaasHost host, int index)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync($"http-soak-{index}", "Synthetic Hotel",
            $"http-soak-{index}@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, $"http-soak-{index}.localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("payment_bank_iban", "TR000000000000000000000000");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var rooms = Enumerable.Range(0, index == 0 ? 20 : 1).Select(i => new Room { Name = "Synthetic " + i,
            RoomCode = (101 + i).ToString(), Capacity = 2, BaseGuestCount = 2, BasePrice = 1000, IsActive = true }).ToArray();
        db.Rooms.AddRange(rooms);
        await db.SaveChangesAsync();
        if (index == 0)
        {
            db.Reservations.AddRange(Enumerable.Range(0, 500).Select(i => new Reservation { RoomId = rooms[0].Id,
                GuestName = "Synthetic historical guest", GuestCount = 2, TotalPrice = 1000, Status = ReservationStatus.CheckedOut,
                CheckInDate = DateTime.Today.AddDays(-1100 + i * 2), CheckOutDate = DateTime.Today.AddDays(-1099 + i * 2) }));
            await db.SaveChangesAsync();
            var protectedValue = sp.GetRequiredService<ISensitiveDataProtector>().Protect("http-soak", "synthetic persistent value");
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("http_soak_protected_value", protectedValue);
        }
        var folder = Path.Combine(host.UploadsPath, "tenants", result.Tenant.Id.ToString("N"), "rooms");
        Directory.CreateDirectory(folder);
        for (var i = 0; i <= Rounds; i++)
        {
            using var image = new MagickImage(index == 0 ? MagickColors.Blue : MagickColors.Green, 1200, 800);
            image.Write(Path.Combine(folder, $"round-{i}.png"), MagickFormat.Png);
        }
        return new(index, result.Tenant.Id, domain.Host, rooms[0].Id, index == 0 ? 500 : 0, rooms.Length);
    }

    private static async Task AuditAsync(IsolatedSaasHost host, IEnumerable<Hotel> hotels, int newBookings, CancellationToken ct)
    {
        foreach (var hotel in hotels)
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id, ct);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(hotel.Rooms, await db.Rooms.CountAsync(ct));
            Assert.Equal(hotel.Historical + newBookings, await db.Reservations.CountAsync(ct));
            Assert.Equal((hotel.Historical + newBookings) * 1000m, await db.Reservations.SumAsync(r => r.TotalPrice, ct));
            Assert.All(await db.Reservations.AsNoTracking().ToListAsync(ct), r =>
            { Assert.Equal(hotel.Id, r.TenantId); Assert.Equal(hotel.Room, r.RoomId); Assert.Equal(0m, r.PaidAmount); });
            Assert.Empty(await db.PaymentEntries.ToListAsync(ct));
            Assert.Empty(await db.Payments.ToListAsync(ct));
            Assert.Equal(newBookings, await db.NotificationOutbox.CountAsync(ct));
        }
    }

    private sealed record QueueState(int Pending, int Completed, int Failed, double OldestSeconds);
    private static async Task<QueueState> QueueAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var all = db.NotificationOutbox.IgnoreQueryFilters();
        var pending = all.Where(x => x.Status == NotificationOutboxStatus.Pending);
        var oldest = await pending.MinAsync(x => (DateTime?)x.CreatedAt);
        return new(await pending.CountAsync(), await all.CountAsync(x => x.Status == NotificationOutboxStatus.Completed),
            await all.CountAsync(x => x.Status == NotificationOutboxStatus.Failed),
            oldest.HasValue ? Math.Max(0, (DateTime.UtcNow - oldest.Value).TotalSeconds) : 0);
    }

    private static async Task<Sample> SampleAsync(IsolatedSaasHost host, Process process)
    {
        var queue = await QueueAsync(host);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT pg_database_size(current_database()), count(*), count(*) FILTER (WHERE wait_event_type = 'Lock') FROM pg_stat_activity WHERE datname = current_database()";
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        process.Refresh();
        return new(queue.Pending, queue.OldestSeconds, reader.GetInt64(0), checked((int)reader.GetInt64(1)),
            checked((int)reader.GetInt64(2)), process.WorkingSet64);
    }

    private static async Task<string> DatabaseDigestAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.OpenConnectionAsync();
        var digest = new StringBuilder();
        var tables = new List<string>();
        await using (var names = db.Database.GetDbConnection().CreateCommand())
        {
            names.CommandText = "SELECT tablename FROM pg_catalog.pg_tables WHERE schemaname = 'public' ORDER BY tablename";
            await using var reader = await names.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        Assert.Contains("__EFMigrationsHistory", tables);
        foreach (var table in tables)
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            // Names come only from this owned test DB's catalog, escaped as identifiers. Raw rows stay in memory.
            command.CommandText = "SELECT COALESCE(jsonb_agg(to_jsonb(r) ORDER BY to_jsonb(r)::text), '[]'::jsonb)::text FROM \""
                + table.Replace("\"", "\"\"") + "\" r";
            var rows = (string)(await command.ExecuteScalarAsync())!;
            digest.Append(table).Append(':').Append(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rows)))).Append('\n');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digest.ToString())));
    }

    private static string UploadDigest(IsolatedSaasHost host)
    {
        var entries = Directory.GetFiles(host.UploadsPath, "*", SearchOption.AllDirectories).Order()
            .Select(p => Path.GetRelativePath(host.UploadsPath, p) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', entries))));
    }

    private static double Percentile(double[] sorted, double percentile) => sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];

    private static async Task ProcessAsync(IServiceProvider sp, ConcurrentDictionary<Guid, int> delivered, CancellationToken ct)
    {
        var tenant = sp.GetRequiredService<ITenantContext>().Tenant.Id;
        await new NotificationOutboxProcessor(sp.GetRequiredService<ApplicationDbContext>(),
            new SyntheticNotifier(() => delivered.AddOrUpdate(tenant, 1, (_, count) => count + 1)), new NotificationDeliveryContext()).ProcessDueAsync(ct);
    }

    private sealed class SyntheticNotifier(Action delivered) : IReservationNotificationService
    {
        public Task SendCheckInRemindersAsync() { delivered(); return Task.CompletedTask; }
        public Task NotifyNewReservationAsync(int id, string? lang = null, bool isUpdate = false) => throw new NotSupportedException();
        public Task NotifyGroupReservationAsync(List<int> ids, string? lang = null, bool isUpdate = false) => throw new NotSupportedException();
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? lang = null) => throw new NotSupportedException();
        public Task NotifyICalReservationAsync(int id, string source, bool isCancelled) => throw new NotSupportedException();
        public Task NotifyBookingBlockedDateAsync(string code, string name, DateTime start, DateTime end, string url) => throw new NotSupportedException();
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int count, bool breakfast, int id, bool autoConfirmed = false) => throw new NotSupportedException();
    }
}
