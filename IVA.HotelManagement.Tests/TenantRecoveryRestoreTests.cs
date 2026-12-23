using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RestoreSeparateOfflineDatabasePreservesEveryBusinessRowFileRelationMoneyAndQuarantine()
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceBefore = await source.DatabaseDigest();
        var sourceFilesBefore = FilesDigest(source.Uploads);
        var protectedBefore = await target.Digest(excludeRestoredBusiness: true);
        var sequenceBefore = await target.SequenceDigest();
        var otherFilesBefore = FilesDigest(target.Uploads);
        var phases = new List<TenantRecoveryPhase>();
        var restored = await Restore(exporter, package, target, progress: new PhaseAction(phases.Add));
        Assert.True(restored.OfflineRestoreVerified);
        Assert.False(restored.ProductionAccepted);
        Assert.False(restored.CrashRecoveryAccepted);
        Assert.Equal(new[] { TenantRecoveryPhase.DataVerified, TenantRecoveryPhase.FilesStaged, TenantRecoveryPhase.FilesPublished }, phases);
        Assert.Equal(package.Report.Tables.Count - 3, restored.RestoredTables.Count);
        foreach (var table in restored.RestoredTables)
            Assert.Equal(package.Report.Tables.Single(t => t.Table == table.Table), table);
        Assert.Equal(1, restored.WithheldCatalogRows);
        Assert.Equal(1, restored.WithheldDomains);
        Assert.Equal(1, restored.WithheldMemberships);
        Assert.Equal(package.Report.Files, restored.VerifiedFiles);
        Assert.Equal(sourceBefore, await source.DatabaseDigest());
        Assert.Equal(sourceFilesBefore, FilesDigest(source.Uploads));
        Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequenceBefore, await target.SequenceDigest()); // service never advances/resets shared sequences
        var afterPackage = await new TenantRecoveryExport(target.Provider).CaptureOfflineCopyAsync(target.Db, target.Uploads, true);
        foreach (var table in restored.RestoredTables)
            Assert.Equal(table, afterPackage.Report.Tables.Single(t => t.Table == table.Table));
        Assert.Equal(package.Report.FilesSha256, afterPackage.Report.FilesSha256);
        Assert.Equal(package.Report.LedgerTotalTry, afterPackage.Report.LedgerTotalTry);
        Assert.Equal(package.Report.ReservationTotals, afterPackage.Report.ReservationTotals);
        Assert.Equal(package.Report.PaymentAmounts, afterPackage.Report.PaymentAmounts);
        Assert.Equal(package.Report.RefundAmounts, afterPackage.Report.RefundAmounts);
        Assert.Equal(otherFilesBefore, FilesDigest(target.Uploads, exclude: target.TenantFiles));
        Assert.Equal(FilesDigest(source.TenantFiles(source.A)), FilesDigest(target.TenantFiles));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.Work));
        Assert.Null(target.Db.Database.CurrentTransaction);

        var catalog = await target.Db.Tenants.AsNoTracking().SingleAsync(t => t.Id == source.A);
        Assert.False(catalog.IsActive);
        Assert.False(catalog.ChannexWebhookEnabled);
        Assert.Equal("[]", catalog.AllowedModulesJson);
        Assert.Empty(await target.Db.TenantDomains.Where(t => t.TenantId == source.A).ToListAsync());
        Assert.Empty(await target.Db.TenantMemberships.Where(t => t.TenantId == source.A).ToListAsync());
        var reservation = await target.Db.Reservations.AsNoTracking().SingleAsync();
        Assert.Equal(source.RoomId, reservation.RoomId);
        Assert.NotNull(reservation.AgencyId);
        Assert.NotNull((await target.Db.Rooms.AsNoTracking().SingleAsync()).RoomTypeId);
        Assert.NotNull((await target.Db.RoomFeatures.AsNoTracking().SingleAsync()).FeatureId);
        Assert.Equal(225.25m, await target.Db.PaymentEntries.SumAsync(e => e.Amount));
        Assert.Equal(800m, reservation.TotalPrice);
        Assert.Equal("EUR", reservation.Currency);
        Assert.Equal(100m, (await target.Db.Payments.SingleAsync()).Amount);
        Assert.Equal(25m, (await target.Db.PaymentRefunds.SingleAsync()).Amount);
        Assert.Contains(await target.Db.PaymentEntries.ToListAsync(), e => e.ReversesEntryId == source.ReversedEntryId);
        Assert.Contains(await target.Db.PaymentEntries.ToListAsync(), e => e.PaymentId.HasValue);
        Assert.Equal("SYNTHETIC-IDENTITY", new TenantSensitiveDataProtector(target.Db, target.Provider).Unprotect("passport", reservation.PassportNumber!));
        await using (var other = target.Context(target.B))
            Assert.Throws<InvalidOperationException>(() => new TenantSensitiveDataProtector(other, target.Provider).Unprotect("passport", reservation.PassportNumber!));
        var newRoom = new Room { Name = "Synthetic next identity", RoomCode = "NEXT" };
        target.Db.Rooms.Add(newRoom);
        await target.Db.SaveChangesAsync();
        Assert.True(newRoom.Id > source.RoomId);
        target.Db.RoomFeatures.Add(new RoomFeature { TenantId = source.A, RoomId = 20000,
            FeatureId = (await target.Db.Features.AsNoTracking().SingleAsync()).Id });
        var rejected = await Assert.ThrowsAsync<DbUpdateException>(() => target.Db.SaveChangesAsync());
        Assert.Equal("23503", Assert.IsType<PostgresException>(rejected.InnerException).SqlState);
        target.Db.ChangeTracker.Clear();
        Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));

        var evidence = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-restore", "restore-summary.json");
        Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
        await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-restore-acceptance-v1", measuredAtUtc = DateTime.UtcNow,
            syntheticDataOnly = true, separateIsolatedPostgreSqlDatabases = true,
            sourceDatabaseAndFilesUnchanged = true, otherTenantAndGlobalIdentityUnchanged = true,
            sharedSequencesUnchangedByRestore = true, subsequentIdentityInsertPassed = true,
            allBusinessRowsAndFilesEqual = true, fkEnforcementPreserved = true,
            catalogDomainsMembershipsQuarantined = true, copiedKeyringPassportDecryptionPassed = true,
            realProcessCrashTested = false, productionAccepted = false, report = restored
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryPhase.DataVerified)]
    [InlineData(TenantRecoveryPhase.FilesPublished)]
    public async Task CancellationAfterRealDatabaseWritesOrPublishedFilesRollsBackAndAllowsRetry(TenantRecoveryPhase phase)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var files = FilesDigest(target.Uploads);
        using var cancellation = new CancellationTokenSource();
        var reached = false;
        var progress = new PhaseAction(p => { if (p == phase) { reached = true; cancellation.Cancel(); } });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Restore(exporter, package, target, progress, cancellation.Token));
        Assert.True(reached);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(files, FilesDigest(target.Uploads));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.Work));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FilePhaseIOExceptionAfterPublishRollsBackDatabaseAndOnlyNewTenantFiles()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var before = await target.Digest();
        var files = FilesDigest(target.Uploads);
        var reached = false;
        await Error("RESTORE_FAILED", () => Restore(exporter, package, target, new PhaseAction(phase =>
        {
            if (phase == TenantRecoveryPhase.FilesPublished) { reached = true; throw new IOException("Synthetic private IO failure"); }
        })));
        Assert.True(reached);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(files, FilesDigest(target.Uploads));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.Work));
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task LatePrimaryKeyCollisionNeverOverwritesAnotherTenantAndRollsBackEarlierInserts()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        await target.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"PaymentEntries\" SET \"Id\"={source.ReversedEntryId} WHERE \"TenantId\"={target.B}");
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var files = FilesDigest(target.Uploads);
        await Error("RESTORE_FAILED", () => Restore(exporter, package, target));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(files, FilesDigest(target.Uploads));
        Assert.False(Directory.Exists(target.TenantFiles));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("identity", "GLOBAL_DEPENDENCY_MISMATCH")]
    [InlineData("language", "GLOBAL_DEPENDENCY_MISMATCH")]
    [InlineData("schema", "TARGET_SCHEMA_MISMATCH")]
    [InlineData("rls", "TARGET_CUSTOM_BEHAVIOR_UNSUPPORTED")]
    [InlineData("sequence", "TARGET_SEQUENCE_BEHIND")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("module", "TARGET_NOT_QUARANTINED")]
    [InlineData("domain", "TARGET_TENANT_NOT_EMPTY")]
    [InlineData("membership", "TARGET_TENANT_NOT_EMPTY")]
    [InlineData("business", "TARGET_TENANT_NOT_EMPTY")]
    [InlineData("journal", "RESTORE_RECONCILIATION_REQUIRED")]
    public async Task IncompatibleOrNonemptyTargetsFailClosedWithoutAnyDataOrFileChanges(string scenario, string code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        switch (scenario)
        {
            case "identity": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"AspNetUsers\" SET \"SecurityStamp\"='synthetic-changed-stamp'"); break;
            case "language": await target.Db.Database.ExecuteSqlRawAsync("DELETE FROM \"Languages\""); break;
            case "schema": await target.Db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Rooms\" ADD COLUMN \"UnknownField\" integer"); break;
            case "rls": await target.Db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Rooms\" ENABLE ROW LEVEL SECURITY"); break;
            case "sequence": await target.SetSequences(1); break;
            case "active": await target.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={source.A}"); break;
            case "module": await target.Db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Tenants\" SET \"AllowedModulesJson\"='[\"reports\"]' WHERE \"Id\"={source.A}"); break;
            case "domain": target.Db.TenantDomains.Add(new TenantDomain { TenantId = source.A, Host = "blocked.example.test" }); await target.Db.SaveChangesAsync(); break;
            case "membership": target.Db.TenantMemberships.Add(new TenantMembership { TenantId = source.A, UserId = (await target.Db.Users.FirstAsync()).Id }); await target.Db.SaveChangesAsync(); break;
            case "business": target.Db.Rooms.Add(new Room { Id = 25000, RoomCode = "occupied", Name = "Keep" }); await target.Db.SaveChangesAsync(); break;
            case "journal":
                var journal = Path.Combine(target.Work, "restore-" + source.A.ToString("N"));
                Directory.CreateDirectory(journal);
                await File.WriteAllTextAsync(Path.Combine(journal, "journal.json"), "{\"Phase\":\"commit-intent\"}");
                break;
        }
        target.Db.ChangeTracker.Clear();
        var before = await target.Digest();
        var files = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        var sequences = await target.SequenceDigest();
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await Error(code, () => Restore(exporter, package, target));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(files, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(sequences, await target.SequenceDigest());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SameSourceTargetWrongKeyPrivateStagingAndReplayAreRejected()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        using var bytes = new MemoryStream();
        await package.WriteToAsync(bytes);
        bytes.Position = 0;
        await Error("SOURCE_AND_TARGET_MUST_DIFFER", () => exporter.RestoreOfflineCopyAsync(source.Db, bytes, source.Uploads, target.Work, true));
        await Error("PACKAGE_INVALID", () => Restore(new TenantRecoveryExport(new EphemeralDataProtectionProvider()), package, target));
        using var embedded = new MemoryStream();
        await package.WriteToAsync(embedded);
        embedded.Position = 0;
        await Error("STAGING_MUST_BE_PRIVATE", () => exporter.RestoreOfflineCopyAsync(target.Db, embedded, target.Uploads,
            Path.Combine(target.Uploads, "private"), true));
        var report = await Restore(exporter, package, target);
        Assert.True(report.OfflineRestoreVerified);
        var after = await target.Digest();
        var files = FilesDigest(target.Uploads);
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        Assert.Equal(after, await target.Digest());
        Assert.Equal(files, FilesDigest(target.Uploads));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ConcurrentRestoreIsRejectedWhileOtherTenantCanStillReadCommittedData()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => Restore(exporter, package, target, new PhaseAction(phase =>
        {
            if (phase == TenantRecoveryPhase.DataVerified)
            {
                reached.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(30));
            }
        })));
        try
        {
            var ready = await Task.WhenAny(first, reached.Task).WaitAsync(TimeSpan.FromSeconds(30));
            if (ready == first) await first;
            Assert.True(reached.Task.IsCompletedSuccessfully);
            await using var competing = target.Context(source.A);
            using var bytes = new MemoryStream();
            await package.WriteToAsync(bytes);
            bytes.Position = 0;
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => exporter.RestoreOfflineCopyAsync(competing, bytes, target.Uploads, target.Work, true));
            await using var other = target.Context(target.B);
            Assert.Equal(1, await other.Rooms.CountAsync());
            Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount));
        }
        finally { release.TrySetResult(); }
        Assert.True((await first).OfflineRestoreVerified);
    }

    private static async Task<TenantRecoveryRestoreReport> Restore(TenantRecoveryExport exporter, TenantRecoveryPackage package,
        RestoreTarget target, IProgress<TenantRecoveryPhase>? progress = null, CancellationToken ct = default)
    {
        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        stream.Position = 0;
        return await exporter.RestoreOfflineCopyAsync(target.Db, stream, target.Uploads, target.Work, true, progress, ct);
    }
    private sealed class PhaseAction(Action<TenantRecoveryPhase> action) : IProgress<TenantRecoveryPhase>
    {
        public void Report(TenantRecoveryPhase phase) => action(phase);
    }
    private static async Task RichSource(Fixture source)
    {
        var type = new RoomType { TenantId = source.A, Name = "Synthetic type" };
        var feature = new Feature { TenantId = source.A, IconClass = "synthetic-feature" };
        var agency = new Agency { TenantId = source.A, Name = "Synthetic agency" };
        source.Db.RoomTypes.Add(type);
        source.Db.Features.Add(feature);
        source.Db.Agencies.Add(agency);
        var room = await source.Db.Rooms.SingleAsync();
        room.RoomType = type;
        var reservation = await source.Db.Reservations.SingleAsync();
        reservation.Agency = agency;
        source.Db.RoomFeatures.Add(new RoomFeature { TenantId = source.A, Room = room, Feature = feature, Quantity = 2 });
        (await source.Db.PaymentEntries.OrderBy(e => e.Id).FirstAsync()).Payment = await source.Db.Payments.SingleAsync();
        await source.Db.SaveChangesAsync();
        source.Db.ChangeTracker.Clear();
    }
    private static string FilesDigest(string root, string? exclude = null)
    {
        var hashes = !Directory.Exists(root) ? [] : Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(f => exclude == null || !Path.GetFullPath(f).StartsWith(Path.GetFullPath(exclude) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/') + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).Order(StringComparer.Ordinal).ToArray();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', hashes))));
    }
    private sealed class RestoreTarget : IAsyncDisposable
    {
        private readonly string database = "IVA_TenantRecovery_" + Guid.NewGuid().ToString("N");
        public Guid A { get; }
        public Guid B { get; } = Guid.NewGuid();
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "iva-restore-" + Guid.NewGuid().ToString("N"));
        public string Uploads => Path.Combine(Root, "uploads");
        public string Work => Path.Combine(Root, "private");
        public string TenantFiles => Path.Combine(Uploads, "tenants", A.ToString("N"));
        public ApplicationDbContext Db { get; private set; } = null!;
        public IDataProtectionProvider Provider { get; private set; } = null!;
        private RestoreTarget(Guid a) => A = a;
        public string ConnectionString => $"Host=localhost;Database={database};Username=postgres;Password=postgres";
        public ApplicationDbContext Context(Guid id, params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(ConnectionString).AddInterceptors(interceptors).Options, new Scope(id));
        public static async Task<RestoreTarget> Create(Fixture source)
        {
            var f = new RestoreTarget(source.A);
            try
            {
                var keys = Path.Combine(f.Root, "keys");
                Directory.CreateDirectory(keys);
                Directory.CreateDirectory(f.Work);
                foreach (var key in Directory.EnumerateFiles(source.Keys)) File.Copy(key, Path.Combine(keys, Path.GetFileName(key)));
                f.Provider = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.RecoveryTests"));
                f.Db = f.Context(source.A);
                await source.Schema.CreateDatabaseAsync(f.database);
                await f.Db.Database.MigrateAsync(); // Each target remains a separate, unseeded schema clone.
                var user = JsonSerializer.Deserialize<ApplicationUser>(JsonSerializer.Serialize(await source.Db.Users.AsNoTracking().SingleAsync()))!;
                var language = JsonSerializer.Deserialize<Language>(JsonSerializer.Serialize(await source.Db.Languages.AsNoTracking().SingleAsync()))!;
                f.Db.Users.Add(user);
                f.Db.Languages.Add(language);
                var catalog = await source.Db.Tenants.AsNoTracking().SingleAsync(t => t.Id == source.A);
                f.Db.Tenants.AddRange(new Tenant { Id = source.A, Slug = catalog.Slug, Name = catalog.Name, TimeZoneId = catalog.TimeZoneId },
                    new Tenant { Id = f.B, Slug = "protected-target", Name = "Protected Target B", IsActive = true });
                await f.Db.SaveChangesAsync();
                await f.SetSequences(30000); // keep automatically created B history IDs outside the source range too
                await using (var db = f.Context(f.B))
                {
                    var room = new Room { Id = 20000, Name = "Keep Target B", RoomCode = "B" };
                    var reservation = new Reservation { Id = 20000, Room = room, GuestName = "Synthetic keep B",
                        CheckInDate = new DateTime(2026, 12, 1), CheckOutDate = new DateTime(2026, 12, 2), TotalPrice = 500, PaidAmount = 50, GuestCount = 1 };
                    db.Reservations.Add(reservation);
                    db.PaymentEntries.Add(new PaymentEntry { Id = 20000, Reservation = reservation, Amount = 50, Date = new DateTime(2026, 10, 20) });
                    await db.SaveChangesAsync();
                }
                var otherFiles = Path.Combine(f.Uploads, "tenants", f.B.ToString("N"));
                Directory.CreateDirectory(otherFiles);
                await File.WriteAllTextAsync(Path.Combine(otherFiles, "keep.txt"), "SYNTHETIC-KEEP-TARGET-B");
                await f.SetSequences(40000); // fixture preparation only, NEVER done by the restore component
                f.Db.ChangeTracker.Clear();
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        private async Task<List<string>> SequenceNames()
        {
            await using var c = new NpgsqlConnection(Db.Database.GetConnectionString());
            await c.OpenAsync();
            var names = new List<string>();
            await using var cmd = new NpgsqlCommand("SELECT sequencename FROM pg_sequences WHERE schemaname='public' ORDER BY sequencename COLLATE \"C\"", c);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            return names;
        }
        public async Task SetSequences(int next)
        {
            foreach (var name in await SequenceNames())
            {
                await using var c = new NpgsqlConnection(Db.Database.GetConnectionString());
                await c.OpenAsync();
                await using var command = new NpgsqlCommand($"ALTER SEQUENCE public.\"{name.Replace("\"", "\"\"")}\" RESTART WITH {next}", c);
                await command.ExecuteNonQueryAsync();
            }
        }
        public async Task<string> SequenceDigest()
        {
            var values = new List<string>();
            foreach (var name in await SequenceNames())
            {
                await using var c = new NpgsqlConnection(Db.Database.GetConnectionString());
                await c.OpenAsync();
                await using var command = new NpgsqlCommand($"SELECT json_build_array(last_value,log_cnt,is_called)::text FROM public.\"{name.Replace("\"", "\"\"")}\"", c);
                values.Add(name + ":" + await command.ExecuteScalarAsync());
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', values))));
        }
        public async Task<string> Digest(bool excludeRestoredBusiness = false)
        {
            var owned = Db.Model.GetEntityTypes().Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType))
                .Select(t => t.GetTableName()!).ToHashSet(StringComparer.Ordinal);
            await using var c = new NpgsqlConnection(Db.Database.GetConnectionString());
            await c.OpenAsync();
            var tables = new List<string>();
            await using (var cmd = new NpgsqlCommand("SELECT tablename FROM pg_tables WHERE schemaname='public' ORDER BY tablename COLLATE \"C\"", c))
            await using (var reader = await cmd.ExecuteReaderAsync())
                while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            var text = new StringBuilder();
            foreach (var table in tables)
            {
                text.Append(table).Append('\n');
                var where = excludeRestoredBusiness && owned.Contains(table) ? "WHERE t.\"TenantId\"<>@tenant" : "";
                await using var cmd = new NpgsqlCommand($"SELECT row_to_json(t)::text FROM public.\"{table.Replace("\"", "\"\"")}\" t {where} ORDER BY row_to_json(t)::text COLLATE \"C\"", c);
                cmd.Parameters.AddWithValue("tenant", A);
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) text.Append(reader.GetString(0)).Append('\n');
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }
        public async ValueTask DisposeAsync()
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(database, "^IVA_TenantRecovery_[0-9a-f]{32}$")) throw new InvalidOperationException();
            if (Db != null) { await Db.Database.EnsureDeletedAsync(); await Db.DisposeAsync(); }
            var resolved = Path.GetFullPath(Root);
            if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))) throw new InvalidOperationException();
            if (!Path.GetFileName(resolved).StartsWith("iva-restore-", StringComparison.Ordinal)) throw new InvalidOperationException();
            if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
        }
    }
}
