using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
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
    public async Task PendingRetryArchiveCompletionPreservesOriginalEvidenceAndRequiresSeparateNormalRestore(bool initiallyStaged, bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, initiallyStaged, oldLease);
        Assert.Equal(TenantRecoveryEvidenceState.PendingArchiveVerified, reviewed.State);
        Assert.Equal(oldLease, reviewed.ArchivedLeasePresent); Assert.False(reviewed.RootLeasePresent);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        var original = FilesDigest(operation);
        var before = await EvidenceDigests(source, target);
        var phases = new List<TenantRecoveryCompletionPhase>();
        var report = await CompleteRetryArchive(exporter, package, target, reviewed, progress: new RetryCompletionAction(phases.Add));
        Assert.Equal(Enum.GetValues<TenantRecoveryCompletionPhase>(), phases);
        Assert.True(report.PendingRetryArchiveCompleted && report.OriginalEvidencePreserved && report.NormalRestoreChecksRequired);
        Assert.False(report.RestoreStarted || report.TenantActivated || report.ProductionAccepted || report.CrashRecoveryAccepted);
        Assert.Equal(reviewed.ArchiveId, report.ArchiveId);
        Assert.Equal(reviewed.JournalSha256, report.JournalSha256); Assert.Equal(reviewed.ReceiptSha256, report.ReceiptSha256);
        Assert.False(Directory.Exists(operation));
        var archive = Path.Combine(target.Work, report.ArchiveId);
        Assert.Equal(original, FilesDigest(archive));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], after[i]);
        var archived = await ReadEvidence(exporter, package, target, report.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, archived.State);
        Assert.True(archived.Current.DataEmpty); Assert.False(archived.Current.DestinationExists);
        Assert.Equal(reviewed.RecordedAtUtc, archived.RecordedAtUtc);
        await Error("RESTORE_JOURNAL_REQUIRED", () => CompleteRetryArchive(exporter, package, target, reviewed));
        await Error("RESTORE_JOURNAL_REQUIRED", () => PrepareRetry(exporter, package, target));
        Assert.Equal(after, await EvidenceDigests(source, target));
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(original, FilesDigest(archive));
        var restored = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], restored[i]);
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(before[4], FilesDigest(target.Uploads, target.TenantFiles));
        var history = await ReadEvidence(exporter, package, target, report.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, history.State);
        Assert.True(history.Current.DataMatchesPackage); Assert.False(history.Current.DataEmpty);
        Assert.Equal(reviewed.RecordedAtUtc, history.RecordedAtUtc);
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "retry-completion"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"core-{initiallyStaged}-{oldLease}.json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-retry-archive-completion-v1", measuredAtUtc = DateTimeOffset.UtcNow,
            initiallyStaged, oldLease, syntheticDataOnly = true, businessTables = report.Current.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, originalReceiptJournalFilesLeaseAndTimePreserved = true,
            sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true, completionChangedSqlOrUploads = false,
            normalRestoreSeparatelyRevalidatedAndReconciled = true, replayRejected = true,
            automaticResumeImplemented = false, webWriteEndpointAdded = false, processKillTested = false,
            productionAccepted = false, crashRecoveryAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("file", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("destination", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("root-lease", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("published", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("review", "RESTORE_RETRY_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("invalid-review", "RESTORE_RETRY_COMPLETION_REVIEW_REQUIRED")]
    [InlineData("receipt", "RESTORE_RETRY_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("finalization", "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_RETRY_COMPLETION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("collision", "RESTORE_EVIDENCE_CONFLICT")]
    public async Task PendingRetryArchiveCompletionRejectsChangedEvidenceAndEarlierPreparationSteps(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = scenario == "finalization" ? await PendingCompletion(exporter, package, target)
            : await PendingRetryArchive(exporter, package, target, false, true,
                scenario == "published" ? TenantRecoveryRetryPhase.DecisionRecorded
                : scenario == "root-lease" ? TenantRecoveryRetryPhase.FilesQuarantined : TenantRecoveryRetryPhase.LeaseArchived);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        switch (scenario)
        {
            case "row": target.Db.Rooms.Add(new Room { Id = 12345, Name = "Synthetic unexpected row", RoomCode = "X" }); await target.Db.SaveChangesAsync(); target.Db.ChangeTracker.Clear(); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(Path.Combine(operation, "files"), "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
            case "destination": Directory.CreateDirectory(target.TenantFiles); break;
            case "review": reviewed = reviewed with { JournalSha256 = new string('0', 64) }; break;
            case "invalid-review": reviewed = reviewed with { ReceiptSha256 = "invalid" }; break;
            case "receipt": await File.AppendAllTextAsync(Path.Combine(operation, "retry.json"), " "); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
            case "collision": Directory.CreateDirectory(Path.Combine(target.Work, reviewed.ArchiveId)); break;
        }
        var before = await EvidenceDigests(source, target);
        await Error(code, () => CompleteRetryArchive(exporter, package, target, reviewed, scenario != "offline", scenario != "decision"));
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.True(Directory.Exists(operation));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PendingRetryArchiveCompletionHonorsExistingAdvisoryAndArchivedLeaseLocksAndCancellation()
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true);
        var before = await EvidenceDigests(source, target);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompleteRetryArchive(exporter, package, target, reviewed, ct: cancellation.Token));
        using (var holder = new FileStream(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "previous-lease"), FileMode.Open, FileAccess.Read, FileShare.None))
            await Error("RESTORE_RETRY_COMPLETION_FAILED", () => CompleteRetryArchive(exporter, package, target, reviewed));
        await using (var holder = new NpgsqlConnection(target.ConnectionString))
        {
            await holder.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
            command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
            await command.ExecuteNonQueryAsync();
            try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => CompleteRetryArchive(exporter, package, target, reviewed)); }
            finally { command.CommandText = "SELECT pg_advisory_unlock(@key)"; Assert.Equal(true, await command.ExecuteScalarAsync()); }
        }
        Assert.Equal(before, await EvidenceDigests(source, target));
        await CompleteRetryArchive(exporter, package, target, reviewed, progress: new RetryCompletionAction(phase =>
        {
            if (phase != TenantRecoveryCompletionPhase.EvidenceVerified) return;
            using var holder = new NpgsqlConnection(target.ConnectionString); holder.Open();
            using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", holder);
            command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
            Assert.Equal(false, command.ExecuteScalar()); // lock still held across the final rename
        }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PendingRetryArchiveCompletionSeparatesPreRenameCancellationFromPostRenameReview(bool afterRename, bool cancel)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true);
        var before = await EvidenceDigests(source, target);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        using var cancellation = new CancellationTokenSource();
        var phaseToStop = afterRename ? TenantRecoveryCompletionPhase.EvidenceArchived : TenantRecoveryCompletionPhase.EvidenceVerified;
        Task Run() => CompleteRetryArchive(exporter, package, target, reviewed, progress: new RetryCompletionAction(phase =>
        {
            if (phase != phaseToStop) return;
            if (cancel) cancellation.Cancel(); else throw new IOException("synthetic checkpoint");
        }), ct: cancellation.Token);
        if (cancel && !afterRename) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (cancel) await Run();
        else await Error(afterRename ? "RESTORE_RETRY_COMPLETION_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_RETRY_COMPLETION_FAILED", Run);
        var id = afterRename ? reviewed.ArchiveId : "restore-" + source.A.ToString("N");
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, id)));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5 || !afterRename) Assert.Equal(before[i], after[i]);
        var evidence = await ReadEvidence(exporter, package, target, id);
        Assert.Equal(afterRename ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, evidence.State);
        Assert.True(evidence.Current.DataEmpty); Assert.False(evidence.Current.DestinationExists);
    }

    private sealed class RetryCompletionAction(Action<TenantRecoveryCompletionPhase> action) : IProgress<TenantRecoveryCompletionPhase>
    {
        public void Report(TenantRecoveryCompletionPhase value) => action(value);
    }

    private static async Task<TenantRecoveryEvidenceReport> PendingRetryArchive(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, bool initiallyStaged, bool oldLease,
        TenantRecoveryRetryPhase point = TenantRecoveryRetryPhase.LeaseArchived)
    {
        await InterruptForRetry(exporter, package, target, initiallyStaged);
        if (oldLease) await File.WriteAllTextAsync(Path.Combine(target.Work, target.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        await Error("RESTORE_RETRY_PREPARATION_FAILED", () => PrepareRetry(exporter, package, target,
            new RetryAction(phase => { if (phase == point) throw new IOException("synthetic stop before final archive rename"); })));
        return await ReadEvidence(exporter, package, target, "restore-" + target.A.ToString("N"));
    }

    private static async Task<TenantRecoveryRetryCompletionReport> CompleteRetryArchive(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, TenantRecoveryEvidenceReport reviewed,
        bool offline = true, bool decision = true, IProgress<TenantRecoveryCompletionPhase>? progress = null, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.CompletePendingRetryArchiveAsync(target.Db, stream, target.Uploads, target.Work,
            reviewed.ReceiptSha256, reviewed.JournalSha256, offline, decision, progress, ct);
    }
}
