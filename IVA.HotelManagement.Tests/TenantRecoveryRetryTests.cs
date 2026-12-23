using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task EmptyRestoreRetryArchivesMatchingStagedOrPublishedFilesAndStaleLeaseBeforeNormalRestore(bool staged, bool staleLease)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceData = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var otherFiles = FilesDigest(target.Uploads);
        var keys = FilesDigest(Path.Combine(target.Root, "keys"));
        await InterruptForRetry(exporter, package, target, staged);
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        var lease = Path.Combine(target.Work, source.A.ToString("N") + ".lock");
        if (staleLease) await File.WriteAllTextAsync(lease, "SYNTHETIC-STALE-LEASE");
        var phases = new List<TenantRecoveryRetryPhase>();
        var report = await PrepareRetry(exporter, package, target, new RetryAction(phases.Add));
        Assert.Equal(Enum.GetValues<TenantRecoveryRetryPhase>(), phases);
        Assert.True(report.RecoveryBlockArchived && report.NormalRestoreChecksRequired && report.RequiresOperatorReview);
        Assert.False(report.RestoreAutomaticallyStarted || report.TenantActivated || report.ProductionAccepted || report.CrashRecoveryAccepted);
        Assert.Equal(staged ? TenantRestoreObservedState.EmptyDataWithStagedFiles : TenantRestoreObservedState.EmptyDataWithPublishedFiles, report.Observed.State);
        Assert.Matches("^retry-" + source.A.ToString("N") + "-[0-9a-f]{32}$", report.ArchiveId);
        var archive = Path.Combine(target.Work, report.ArchiveId);
        Assert.Equal(journal, await File.ReadAllBytesAsync(Path.Combine(archive, "journal.json")));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(journal)), report.JournalSha256);
        Assert.Equal(FilesDigest(source.TenantFiles(source.A)), FilesDigest(Path.Combine(archive, "files")));
        if (staleLease) Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(Path.Combine(archive, "previous-lease")));
        else Assert.False(File.Exists(Path.Combine(archive, "previous-lease")));
        Assert.False(File.Exists(lease) || Directory.Exists(target.TenantFiles) || Directory.Exists(Path.GetDirectoryName(JournalPath(target))));
        var receiptBytes = await File.ReadAllBytesAsync(Path.Combine(archive, "retry.json"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(receiptBytes)), report.ReceiptSha256);
        using var envelope = JsonDocument.Parse(receiptBytes);
        var protectedBytes = envelope.RootElement.GetProperty("Protected").GetBytesFromBase64();
        var protector = source.Provider.CreateProtector("IVA.TenantRecovery.OfflineRetry.v1", source.A.ToString("N"));
        using var receipt = JsonDocument.Parse(protector.Unprotect(protectedBytes));
        Assert.Equal(report.ArchiveId, receipt.RootElement.GetProperty("ArchiveId").GetString());
        Assert.Equal(report.JournalSha256, receipt.RootElement.GetProperty("JournalSha256").GetString());
        Assert.Equal(report.Observed.State.ToString(), receipt.RootElement.GetProperty("ObservedState").GetString());
        protectedBytes[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => protector.Unprotect(protectedBytes));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(otherFiles, FilesDigest(target.Uploads));
        Assert.Equal(0, await target.Db.Reservations.CountAsync()); // preparation never starts a restore
        var evidence = FilesDigest(archive);
        await Error("RESTORE_JOURNAL_REQUIRED", () => PrepareRetry(exporter, package, target));
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(evidence, FilesDigest(archive));
        Assert.Equal(before, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(otherFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(keys, FilesDigest(Path.Combine(target.Root, "keys")));
        Assert.Equal(sourceData, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-retry");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"{(staged ? "staged" : "published")}-{staleLease}.json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-retry-v1", measuredAtUtc = DateTime.UtcNow, staged, staleLease,
            syntheticDataOnly = true, businessTables = report.Observed.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, journalReceiptFilesAndLeasePreserved = true,
            preparationChangedSqlOrStartedRestore = false, normalRestoreRevalidatedAndMatchedPackage = true,
            sourceOtherTenantIdentitySequencesAndKeysUnchanged = true,
            productionAccepted = false, crashRecoveryAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryRetryPhase.DecisionRecorded)]
    [InlineData(TenantRecoveryRetryPhase.FilesQuarantined)]
    [InlineData(TenantRecoveryRetryPhase.LeaseArchived)]
    [InlineData(TenantRecoveryRetryPhase.EvidenceArchived)]
    public async Task RetryPreparationFaultsPreserveEvidenceAndBlockReplayUntilArchiveIsComplete(TenantRecoveryRetryPhase point)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        await File.WriteAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        var before = await target.Digest();
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        await Error(point == TenantRecoveryRetryPhase.EvidenceArchived ? "RESTORE_RETRY_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_RETRY_PREPARATION_FAILED",
            () => PrepareRetry(exporter, package, target, new RetryAction(phase => { if (phase == point) throw new IOException("synthetic failure"); })));
        await AssertInterruptedRetryEvidence(source, target, journal, point);
        Assert.Equal(before, await target.Digest());
        if (point == TenantRecoveryRetryPhase.EvidenceArchived)
        {
            var archive = Directory.EnumerateDirectories(target.Work, "retry-*").Single();
            var evidence = FilesDigest(archive);
            Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
            Assert.Equal(evidence, FilesDigest(archive));
        }
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", "RESTORE_EMPTY_MATCH_REQUIRED")]
    [InlineData("file", "RESTORE_EMPTY_MATCH_REQUIRED")]
    [InlineData("committed", "RESTORE_EMPTY_MATCH_REQUIRED")]
    [InlineData("receipt", "RESTORE_JOURNAL_INCOMPLETE")]
    [InlineData("lease-directory", "RESTORE_LEASE_INVALID")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("package", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "EMPTY_RESULT_RETRY_ACKNOWLEDGEMENT_REQUIRED")]
    public async Task RetryPreparationRevalidatesCurrentEvidenceAndRejectsUnsafeDecisions(string scenario, string code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        if (scenario == "committed")
        {
            await using var context = target.Context(source.A, new InterruptCommit(false));
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, context));
        }
        else await InterruptForRetry(exporter, package, target, false);
        _ = await Inspect(exporter, package, target); // this earlier report is never authority for mutation
        switch (scenario)
        {
            case "row":
                target.Db.Rooms.Add(new Room { Id = 12345, Name = "Synthetic unexpected row", RoomCode = "X" });
                await target.Db.SaveChangesAsync(); target.Db.ChangeTracker.Clear(); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic mismatch"); break;
            case "receipt": await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "retry.json"), "synthetic partial receipt"); break;
            case "lease-directory": Directory.CreateDirectory(Path.Combine(target.Work, source.A.ToString("N") + ".lock")); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
            case "package":
                await source.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic-new-snapshot'");
                package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true); break;
        }
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        await Error(code, () => PrepareRetry(exporter, package, target, offline: scenario != "offline", acknowledge: scenario != "decision"));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Empty(Directory.EnumerateDirectories(target.Work, "retry-*"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RetryPreparationHonorsLocksAndCancellationBeforeWritingAndCompletesAfterItsFirstWrite()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        var work = FilesDigest(target.Work);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrepareRetry(exporter, package, target, ct: cancelled.Token));
        await using var holder = new NpgsqlConnection(target.ConnectionString);
        await holder.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
        command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
        await command.ExecuteNonQueryAsync();
        try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => PrepareRetry(exporter, package, target)); }
        finally { command.CommandText = "SELECT pg_advisory_unlock(@key)"; Assert.Equal(true, await command.ExecuteScalarAsync()); }
        Assert.Equal(work, FilesDigest(target.Work));
        using var lateCancellation = new CancellationTokenSource();
        var report = await PrepareRetry(exporter, package, target, new RetryAction(phase =>
        {
            if (phase == TenantRecoveryRetryPhase.DecisionRecorded) lateCancellation.Cancel();
        }), ct: lateCancellation.Token);
        Assert.True(lateCancellation.IsCancellationRequested && report.RecoveryBlockArchived);
        Assert.Equal(0, await target.Db.Reservations.CountAsync());
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
    }

    private sealed class RetryAction(Action<TenantRecoveryRetryPhase> action) : IProgress<TenantRecoveryRetryPhase>
    {
        public void Report(TenantRecoveryRetryPhase value) => action(value);
    }

    private static async Task<TenantRecoveryRetryReport> PrepareRetry(TenantRecoveryExport exporter, TenantRecoveryPackage package,
        RestoreTarget target, IProgress<TenantRecoveryRetryPhase>? progress = null, bool offline = true, bool acknowledge = true, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.PrepareInterruptedOfflineRetryAsync(target.Db, stream, target.Uploads, target.Work, offline, acknowledge, progress, ct);
    }

    private static async Task InterruptForRetry(TenantRecoveryExport exporter, TenantRecoveryPackage package, RestoreTarget target, bool staged)
    {
        var interruption = new InterruptCommit(true, target.ConnectionString);
        await using var context = target.Context(target.A, interruption);
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => exporter.RestoreOfflineCopyAsync(context, stream, target.Uploads, target.Work, true,
            staged ? new PhaseAction(phase =>
            {
                if (phase != TenantRecoveryPhase.FilesStaged) return;
                Task.Run(() => interruption.Terminate((NpgsqlConnection)context.Database.GetDbConnection())).GetAwaiter().GetResult();
                throw new IOException("synthetic failure after real backend termination");
            }) : null));
        Assert.True(interruption.BackendTerminated);
    }

    private static async Task AssertInterruptedRetryEvidence(Fixture source, RestoreTarget target, byte[] journal, TenantRecoveryRetryPhase point)
    {
        var complete = point == TenantRecoveryRetryPhase.EvidenceArchived;
        var operation = complete ? Directory.EnumerateDirectories(target.Work, "retry-*").Single() : Path.GetDirectoryName(JournalPath(target))!;
        Assert.Equal(journal, await File.ReadAllBytesAsync(Path.Combine(operation, "journal.json")));
        Assert.True(File.Exists(Path.Combine(operation, "retry.json")));
        var files = point == TenantRecoveryRetryPhase.DecisionRecorded ? target.TenantFiles : Path.Combine(operation, "files");
        Assert.Equal(FilesDigest(source.TenantFiles(source.A)), FilesDigest(files));
        var lease = point is TenantRecoveryRetryPhase.DecisionRecorded or TenantRecoveryRetryPhase.FilesQuarantined
            ? Path.Combine(target.Work, source.A.ToString("N") + ".lock") : Path.Combine(operation, "previous-lease");
        Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(lease));
        if (!complete)
        {
            var exporter = new TenantRecoveryExport(source.Provider);
            var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
            var work = FilesDigest(target.Work); var uploads = FilesDigest(target.Uploads);
            await Error("RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
            await Error(point switch
            {
                TenantRecoveryRetryPhase.DecisionRecorded => "TARGET_FILES_NOT_EMPTY",
                TenantRecoveryRetryPhase.FilesQuarantined => "RESTORE_BUSY_OR_INTERRUPTED",
                _ => "RESTORE_RECONCILIATION_REQUIRED"
            }, () => Restore(exporter, package, target));
            Assert.Equal(work, FilesDigest(target.Work)); Assert.Equal(uploads, FilesDigest(target.Uploads));
        }
    }

    private static async Task AssertRetriedContent(Fixture source, RestoreTarget target, TenantRecoveryExport exporter, TenantRecoveryPackage package)
    {
        var actual = await exporter.CaptureOfflineCopyAsync(target.Db, target.Uploads, true);
        foreach (var table in package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships"))
            Assert.Equal(table, actual.Report.Tables.Single(t => t.Table == table.Table));
        Assert.Equal(package.Report.FilesSha256, actual.Report.FilesSha256);
        Assert.Equal(package.Report.LedgerTotalTry, actual.Report.LedgerTotalTry);
        Assert.Equal(package.Report.ReservationTotals, actual.Report.ReservationTotals);
        Assert.Equal(package.Report.PaymentAmounts, actual.Report.PaymentAmounts);
        Assert.Equal(package.Report.RefundAmounts, actual.Report.RefundAmounts);
    }
}
