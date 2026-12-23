using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Data;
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
    public async Task RealPostgreSqlBackendTerminationAtCommitLeavesEvidenceAndReadOnlyInspectionFindsEmptyData()
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceBefore = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var protectedFiles = FilesDigest(target.Uploads);
        var interruption = new InterruptCommit(terminateBackend: true, target.ConnectionString);
        await using (var interrupted = target.Context(source.A, interruption))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        Assert.True(interruption.Triggered);
        Assert.True(interruption.BackendTerminated);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(protectedFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(FilesDigest(source.TenantFiles(source.A)), FilesDigest(target.TenantFiles));
        Assert.True(File.Exists(JournalPath(target)));
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        var inspection = await Inspect(exporter, package, target);
        Assert.Equal(TenantRestoreObservedState.EmptyDataWithPublishedFiles, inspection.State);
        Assert.True(inspection.ReadOnly && inspection.RequiresOperatorReview && inspection.DataEmpty && inspection.PublishedFilesMatch);
        Assert.False(inspection.DataMatchesPackage || inspection.StageExists || inspection.ProductionAccepted || inspection.CrashRecoveryAccepted);
        Assert.Equal(57, inspection.BusinessTables);
        Assert.Equal("commit-intent", inspection.JournalPhase);
        Assert.Equal(JsonSerializer.Serialize(inspection), JsonSerializer.Serialize(await Inspect(exporter, package, target)));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(sourceBefore, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        await SaveInterruptionEvidence("backend-termination", inspection, realBackendTermination: true);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SuccessfulDatabaseCommitWithInjectedAcknowledgementLossIsReconciledWithoutDeletingOrReplaying()
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceBefore = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var protectedBefore = await target.Digest(excludeRestoredBusiness: true);
        var sequences = await target.SequenceDigest();
        var otherFiles = FilesDigest(target.Uploads);
        var interruption = new InterruptCommit(terminateBackend: false);
        await using (var interrupted = target.Context(source.A, interruption))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        Assert.True(interruption.Triggered);
        Assert.False(interruption.BackendTerminated);
        Assert.True(File.Exists(JournalPath(target)));
        var before = await target.Digest();
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        var inspection = await Inspect(exporter, package, target);
        Assert.Equal(TenantRestoreObservedState.CommittedDataAndFilesMatch, inspection.State);
        Assert.True(inspection.ReadOnly && inspection.RequiresOperatorReview && inspection.DataMatchesPackage && inspection.PublishedFilesMatch);
        Assert.False(inspection.DataEmpty || inspection.StageExists || inspection.ProductionAccepted || inspection.CrashRecoveryAccepted);
        Assert.Equal("commit-intent", inspection.JournalPhase); // phase alone cannot tell these two outcomes apart
        var recaptured = await exporter.CaptureOfflineCopyAsync(target.Db, target.Uploads, true);
        foreach (var table in package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships"))
            Assert.Equal(table, recaptured.Report.Tables.Single(t => t.Table == table.Table));
        Assert.Equal(package.Report.FilesSha256, recaptured.Report.FilesSha256);
        Assert.Equal(package.Report.LedgerTotalTry, recaptured.Report.LedgerTotalTry);
        Assert.Equal(package.Report.PaymentAmounts, recaptured.Report.PaymentAmounts);
        Assert.Equal(package.Report.RefundAmounts, recaptured.Report.RefundAmounts);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(otherFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(sourceBefore, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        var safeReport = JsonSerializer.Serialize(inspection);
        Assert.DoesNotContain("SYNTHETIC", safeReport);
        Assert.DoesNotContain("example.test", safeReport);
        await SaveInterruptionEvidence("acknowledgement-loss", inspection, realBackendTermination: false);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", null)]
    [InlineData("file", null)]
    [InlineData("missing-file", null)]
    [InlineData("stage-conflict", null)]
    [InlineData("journal", "RESTORE_JOURNAL_INVALID")]
    [InlineData("legacy-journal", "RESTORE_JOURNAL_VERSION_UNSUPPORTED")]
    [InlineData("journal-next", "RESTORE_JOURNAL_INCOMPLETE")]
    [InlineData("different-package", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("different-root", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("identity", "GLOBAL_DEPENDENCY_MISMATCH")]
    [InlineData("rls", "TARGET_CUSTOM_BEHAVIOR_UNSUPPORTED")]
    public async Task InspectionRejectsOrReportsConflictingEvidenceWithoutChangingIt(string scenario, string? code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var interrupted = target.Context(source.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        var inspectionUploads = target.Uploads;
        switch (scenario)
        {
            case "row": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic-mismatch' WHERE \"TenantId\"={0}", source.A); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic-mismatch"); break;
            case "missing-file": File.Delete(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First()); break;
            case "stage-conflict": Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "files")); break;
            case "journal":
                var envelope = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(JournalPath(target)));
                var bytes = envelope.GetProperty("Protected").GetBytesFromBase64();
                bytes[^1] ^= 1;
                await File.WriteAllTextAsync(JournalPath(target), JsonSerializer.Serialize(new { Version = 2, Protected = bytes }));
                break;
            case "legacy-journal": await File.WriteAllTextAsync(JournalPath(target), "{\"Version\":1,\"Phase\":\"committed\"}"); break;
            case "journal-next": await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "journal.next"), "synthetic-interrupted-write"); break;
            case "different-package":
                await source.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic-new-snapshot'");
                package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
                break;
            case "different-root": inspectionUploads = Path.Combine(target.Root, "different-uploads"); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
            case "identity": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"AspNetUsers\" SET \"SecurityStamp\"='synthetic-mismatch'"); break;
            case "rls": await target.Db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Rooms\" ENABLE ROW LEVEL SECURITY"); break;
        }
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        if (code != null) await Error(code, () => Inspect(exporter, package, target, uploads: inspectionUploads));
        else Assert.Equal(TenantRestoreObservedState.ManualReviewRequired, (await Inspect(exporter, package, target)).State);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task InspectionRefusesActiveRestoreAndRequiresExistingJournalAndOfflineAcknowledgement()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await Error("RESTORE_JOURNAL_REQUIRED", () => Inspect(exporter, package, target));
        await Error("OFFLINE_ACKNOWLEDGEMENT_REQUIRED", () => Inspect(exporter, package, target, offline: false));
        var reached = false;
        await Error("RESTORE_FAILED", () => Restore(exporter, package, target, new PhaseAction(phase =>
        {
            if (phase != TenantRecoveryPhase.FilesStaged) return;
            reached = true;
            // Separate context/connection, same private root: active FileShare.None lease must win.
            using var context = target.Context(source.A);
            Task.Run(() => Error("RESTORE_BUSY_OR_INTERRUPTED", () => Inspect(exporter, package, target, context))).GetAwaiter().GetResult();
            throw new IOException("synthetic rollback after inspection probe");
        })));
        Assert.True(reached);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target.Work));
        Assert.False(Directory.Exists(target.TenantFiles));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RealBackendTerminationBeforePublicationPreservesPrivateStagingAndStaleLeaseIsNeverDeletedByInspection()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceBefore = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var uploads = FilesDigest(target.Uploads);
        var interruption = new InterruptCommit(true, target.ConnectionString);
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target, new PhaseAction(phase =>
        {
            if (phase != TenantRecoveryPhase.FilesStaged) return;
            Task.Run(() => interruption.Terminate((NpgsqlConnection)target.Db.Database.GetDbConnection())).GetAwaiter().GetResult();
            throw new IOException("synthetic failure after actual provider termination");
        })));
        Assert.True(interruption.BackendTerminated);
        // A process crash can leave a stale marker; inspection may read it, never remove it.
        var staleLease = Path.Combine(target.Work, source.A.ToString("N") + ".lock");
        await File.WriteAllTextAsync(staleLease, "synthetic-stale-lease");
        var work = FilesDigest(target.Work);
        await using var cleanContext = target.Context(source.A);
        var inspection = await Inspect(exporter, package, target, cleanContext);
        Assert.Equal(TenantRestoreObservedState.EmptyDataWithStagedFiles, inspection.State);
        Assert.True(inspection.DataEmpty && inspection.StagedFilesMatch && inspection.StageExists);
        Assert.False(inspection.DataMatchesPackage || inspection.DestinationExists || inspection.PublishedFilesMatch);
        Assert.Equal("staging", inspection.JournalPhase);
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(sourceBefore, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.True(File.Exists(staleLease));
        await SaveInterruptionEvidence("staged-backend-termination", inspection, realBackendTermination: true);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task InspectionBindsDatabaseTenantKeysAndWorkRootAndReleasesItsSessionLock()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var interrupted = target.Context(source.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        var before = await target.Digest();
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        var builder = new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "IVA_TenantRecovery_" + Guid.NewGuid().ToString("N") };
        await using (var nonexistentTarget = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(builder.ConnectionString).Options, new Scope(source.A)))
        {
            await Error("RESTORE_JOURNAL_MISMATCH", () => Inspect(exporter, package, target, nonexistentTarget));
            Assert.Equal(System.Data.ConnectionState.Closed, nonexistentTarget.Database.GetDbConnection().State);
        }
        await using (var wrongTenant = target.Context(target.B))
            await Error("PACKAGE_INVALID", () => Inspect(exporter, package, target, wrongTenant));
        await Error("PACKAGE_INVALID", () => Inspect(new TenantRecoveryExport(new EphemeralDataProtectionProvider()), package, target));
        var differentWork = Path.Combine(target.Root, "different-private");
        var copy = Path.Combine(differentWork, "restore-" + source.A.ToString("N"));
        Directory.CreateDirectory(copy);
        File.Copy(JournalPath(target), Path.Combine(copy, "journal.json"));
        var copiedBefore = FilesDigest(differentWork);
        using (var stream = new MemoryStream())
        {
            await package.WriteToAsync(stream);
            stream.Position = 0;
            await Error("RESTORE_JOURNAL_MISMATCH", () => exporter.InspectInterruptedOfflineCopyAsync(target.Db, stream, target.Uploads, differentWork, true));
        }
        await using var control = new NpgsqlConnection(target.ConnectionString);
        await control.OpenAsync();
        var key = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(source.A.ToByteArray()), 0);
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", control))
        {
            command.Parameters.AddWithValue("key", key);
            await command.ExecuteScalarAsync();
        }
        try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => Inspect(exporter, package, target)); }
        finally
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", control);
            command.Parameters.AddWithValue("key", key);
            Assert.Equal(true, await command.ExecuteScalarAsync());
        }
        Assert.Equal(TenantRestoreObservedState.CommittedDataAndFilesMatch, (await Inspect(exporter, package, target)).State);
        Assert.Equal(TenantRestoreObservedState.CommittedDataAndFilesMatch, (await Inspect(exporter, package, target)).State);
        // Prove the session lock was released even though target.Db had to open its connection.
        await using (var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", control))
        {
            command.Parameters.AddWithValue("key", key);
            Assert.Equal(true, await command.ExecuteScalarAsync());
        }
        await using (var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", control))
        {
            command.Parameters.AddWithValue("key", key);
            Assert.Equal(true, await command.ExecuteScalarAsync());
        }
        Assert.Equal(before, await target.Digest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(copiedBefore, FilesDigest(differentWork));
    }

    private static string JournalPath(RestoreTarget target) => Path.Combine(target.Work, "restore-" + target.A.ToString("N"), "journal.json");
    private static async Task<TenantRecoveryRestoreReport> RunInterruptedRestore(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, ApplicationDbContext context)
    {
        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        stream.Position = 0;
        return await exporter.RestoreOfflineCopyAsync(context, stream, target.Uploads, target.Work, true);
    }
    private static async Task<TenantRecoveryInspectionReport> Inspect(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, ApplicationDbContext? context = null, string? uploads = null, bool offline = true)
    {
        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        stream.Position = 0;
        return await exporter.InspectInterruptedOfflineCopyAsync(context ?? target.Db, stream, uploads ?? target.Uploads, target.Work, offline);
    }
    private static async Task SaveInterruptionEvidence(string scenario, TenantRecoveryInspectionReport inspection, bool realBackendTermination)
    {
        var path = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-interruption", scenario + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-interruption-v1", measuredAtUtc = DateTime.UtcNow, scenario,
            observedState = inspection.State.ToString(), report = inspection, syntheticDataOnly = true,
            realPostgreSqlBackendTermination = realBackendTermination,
            injectedPostCommitAcknowledgementLoss = !realBackendTermination,
            sourceAndOtherTenantUnchanged = true, sharedIdentityAndSequencesUnchanged = true,
            inspectionChangedDatabaseOrFiles = false, automaticReplayOrCleanup = false,
            realProcessCrashTested = false, realNetworkResponseLossTested = false, postgresServerRestartTested = false,
            productionAccepted = false, productionTenTenantCapacityAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class InterruptCommit(bool terminateBackend, string? controlConnectionString = null) : DbTransactionInterceptor
    {
        public bool Triggered { get; private set; }
        public bool BackendTerminated { get; private set; }
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!terminateBackend) return result;
            var connection = Assert.IsType<NpgsqlConnection>(transaction.Connection);
            await Terminate(connection, cancellationToken);
            Triggered = true;
            return result; // execute the actual COMMIT on the terminated provider connection
        }
        public async Task Terminate(NpgsqlConnection connection, CancellationToken cancellationToken = default)
        {
            var builder = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            Assert.True(builder.Host is "localhost" or "127.0.0.1" && Regex.IsMatch(builder.Database ?? "", "^IVA_TenantRecovery_[0-9a-f]{32}$"));
            var controlBuilder = new NpgsqlConnectionStringBuilder(controlConnectionString);
            Assert.Equal(builder.Host, controlBuilder.Host);
            Assert.Equal(builder.Database, controlBuilder.Database);
            // Only this new fake target's exact backend is terminated. Never restart shared PG/Docker.
            // Open connections redact their password; use the original private fixture configuration.
            await using var control = new NpgsqlConnection(controlConnectionString);
            await control.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                WHERE pid=@pid AND datname=current_database() AND backend_type='client backend' AND pid<>pg_backend_pid()
                """, control);
            command.Parameters.AddWithValue("pid", connection.ProcessID);
            BackendTerminated = Equals(true, await command.ExecuteScalarAsync(cancellationToken));
            Assert.True(BackendTerminated);
        }
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (!terminateBackend)
            {
                Triggered = true;
                // The provider committed successfully; this precisely labels injected acknowledgement
                // failure. It is not claimed to be a real TCP/OS/server crash.
                throw new IOException("Synthetic post-commit acknowledgement loss");
            }
            return Task.CompletedTask;
        }
    }
}
