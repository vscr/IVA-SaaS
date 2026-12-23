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
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EarlyRetryPreparationPreservesDecisionThenRequiresSeparateArchiveAndNormalRestore(bool staged, bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, staged, oldLease,
            staged ? TenantRecoveryRetryPhase.FilesQuarantined : TenantRecoveryRetryPhase.DecisionRecorded);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        var receipt = await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json"));
        var before = await EvidenceDigests(source, target);
        var otherUploads = FilesDigest(target.Uploads, target.TenantFiles);
        var phases = new List<TenantRecoveryRetryPreparationPhase>();
        var report = await PreparePendingRetry(exporter, package, target, reviewed, progress: new EarlyRetryAction(phases.Add));
        Assert.Equal(Enum.GetValues<TenantRecoveryRetryPreparationPhase>(), phases);
        Assert.True(report.PendingRetryArchivePrepared && report.OriginalEvidencePreserved && report.SeparateArchiveCompletionRequired);
        Assert.False(report.ArchiveCompleted || report.RestoreStarted || report.TenantActivated || report.ProductionAccepted || report.CrashRecoveryAccepted);
        Assert.Equal(reviewed.ArchiveId, report.ArchiveId);
        Assert.Equal(reviewed.ReceiptSha256, report.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, report.JournalSha256);
        Assert.Equal(journal, await File.ReadAllBytesAsync(JournalPath(target)));
        Assert.Equal(receipt, await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json")));
        Assert.Equal(FilesDigest(source.TenantFiles(source.A)), FilesDigest(Path.Combine(operation, "files")));
        if (oldLease) Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(Path.Combine(operation, "previous-lease")));
        Assert.False(File.Exists(Path.Combine(target.Work, target.A.ToString("N") + ".lock")));
        Assert.False(Directory.Exists(target.TenantFiles));
        Assert.False(Directory.Exists(Path.Combine(target.Work, report.ArchiveId)));
        var after = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 2, 3, 6 }) Assert.Equal(before[i], after[i]);
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles));
        var prepared = await ReadEvidence(exporter, package, target, "restore-" + target.A.ToString("N"));
        Assert.Equal(TenantRecoveryEvidenceState.PendingArchiveVerified, prepared.State);
        Assert.False(prepared.RootLeasePresent); Assert.Equal(oldLease, prepared.ArchivedLeasePresent);
        Assert.Equal(reviewed.RecordedAtUtc, prepared.RecordedAtUtc);
        await Error("RESTORE_RETRY_PREPARATION_MATCH_REQUIRED", () => PreparePendingRetry(exporter, package, target, prepared));
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
        Assert.Equal(after, await EvidenceDigests(source, target));
        var preserved = FilesDigest(operation);
        await CompleteRetryArchive(exporter, package, target, prepared);
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(preserved, FilesDigest(Path.Combine(target.Work, report.ArchiveId)));
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "retry-preparation"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"core-{staged}-{oldLease}.json"), JsonSerializer.Serialize(new
        {
            format = "iva-pending-retry-preparation-v1", measuredAtUtc = DateTimeOffset.UtcNow, staged, oldLease,
            syntheticDataOnly = true, businessTables = prepared.Current.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, originalJournalReceiptDecisionFilesAndLeasePreserved = true,
            sourceOtherTenantIdentitySequencesAndKeysUnchanged = true, automaticRestoreStarted = false,
            separateArchiveAndNormalRestoreRevalidatedAndReconciled = true,
            webAuthorityAdded = false, processKillTested = false, productionAccepted = false, crashRecoveryAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("file", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("both-files", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("both-leases", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("lease-directory", "RESTORE_LEASE_INVALID")]
    [InlineData("review", "RESTORE_RETRY_PREPARATION_EVIDENCE_CHANGED")]
    [InlineData("invalid-review", "RESTORE_RETRY_PREPARATION_REVIEW_REQUIRED")]
    [InlineData("receipt", "RESTORE_RETRY_PREPARATION_EVIDENCE_CHANGED")]
    [InlineData("tampered", "RESTORE_RECEIPT_INVALID")]
    [InlineData("finalization", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("late", "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_RETRY_PREPARATION_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("collision", "RESTORE_EVIDENCE_CONFLICT")]
    public async Task EarlyRetryPreparationRejectsConflictingChangedOrUnreviewedEvidenceWithoutMutation(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = scenario == "finalization" ? await PendingCompletion(exporter, package, target)
            : await PendingRetryArchive(exporter, package, target, false, true,
                scenario == "late" ? TenantRecoveryRetryPhase.LeaseArchived : TenantRecoveryRetryPhase.DecisionRecorded);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        switch (scenario)
        {
            case "row": target.Db.Rooms.Add(new Room { Id = 12345, Name = "Synthetic conflict", RoomCode = "X" }); await target.Db.SaveChangesAsync(); target.Db.ChangeTracker.Clear(); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
            case "both-files": Directory.CreateDirectory(Path.Combine(operation, "files")); break;
            case "both-leases": await File.WriteAllTextAsync(Path.Combine(operation, "previous-lease"), "SYNTHETIC-CONFLICT"); break;
            case "lease-directory": File.Delete(Path.Combine(target.Work, target.A.ToString("N") + ".lock")); Directory.CreateDirectory(Path.Combine(target.Work, target.A.ToString("N") + ".lock")); break;
            case "review": reviewed = reviewed with { JournalSha256 = new string('0', 64) }; break;
            case "invalid-review": reviewed = reviewed with { ReceiptSha256 = "invalid" }; break;
            case "receipt": await File.AppendAllTextAsync(Path.Combine(operation, "retry.json"), " "); break;
            case "tampered": await File.WriteAllTextAsync(Path.Combine(operation, "retry.json"), "{\"Version\":1,\"Protected\":\"AA==\"}"); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
            case "collision": Directory.CreateDirectory(Path.Combine(target.Work, reviewed.ArchiveId)); break;
        }
        var before = await EvidenceDigests(source, target);
        await Error(code, () => PreparePendingRetry(exporter, package, target, reviewed, scenario != "offline", scenario != "decision"));
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task EarlyRetryPreparationHonorsLeaseSessionLocksAndPreMoveCancellation()
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true, TenantRecoveryRetryPhase.DecisionRecorded);
        var before = await EvidenceDigests(source, target);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PreparePendingRetry(exporter, package, target, reviewed, ct: cancellation.Token));
        using (var holder = new FileStream(Path.Combine(target.Work, target.A.ToString("N") + ".lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => PreparePendingRetry(exporter, package, target, reviewed));
        await using (var holder = new NpgsqlConnection(target.ConnectionString))
        {
            await holder.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
            command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
            await command.ExecuteNonQueryAsync();
            try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => PreparePendingRetry(exporter, package, target, reviewed)); }
            finally { command.CommandText = "SELECT pg_advisory_unlock(@key)"; Assert.Equal(true, await command.ExecuteScalarAsync()); }
        }
        Assert.Equal(before, await EvidenceDigests(source, target));
        await PreparePendingRetry(exporter, package, target, reviewed, progress: new EarlyRetryAction(_ =>
        {
            using var holder = new NpgsqlConnection(target.ConnectionString); holder.Open();
            using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", holder);
            command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
            Assert.Equal(false, command.ExecuteScalar());
        }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryRetryPreparationPhase.EvidenceVerified, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.EvidenceVerified, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.FilesQuarantined, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.FilesQuarantined, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.LeaseArchived, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.LeaseArchived, true)]
    public async Task EarlyRetryPreparationDistinguishesNoMoveCancellationFromPartialMovement(TenantRecoveryRetryPreparationPhase stop, bool cancel)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, true, TenantRecoveryRetryPhase.DecisionRecorded);
        var before = await EvidenceDigests(source, target);
        using var cancellation = new CancellationTokenSource();
        Task Run() => PreparePendingRetry(exporter, package, target, reviewed, progress: new EarlyRetryAction(phase =>
        {
            if (phase != stop) return;
            if (cancel) cancellation.Cancel(); else throw new IOException("synthetic checkpoint");
        }), ct: cancellation.Token);
        if (stop == TenantRecoveryRetryPreparationPhase.EvidenceVerified && cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (cancel) await Run();
        else await Error(stop == TenantRecoveryRetryPreparationPhase.EvidenceVerified ? "RESTORE_RETRY_PENDING_PREPARATION_FAILED"
            : "RESTORE_RETRY_PREPARATION_MOVED_REVIEW_REQUIRED", Run);
        var current = await ReadEvidence(exporter, package, target, "restore-" + target.A.ToString("N"));
        Assert.Equal(reviewed.ReceiptSha256, current.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, current.JournalSha256);
        Assert.Equal(reviewed.RecordedAtUtc, current.RecordedAtUtc);
        var after = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 2, 3, 6 }) Assert.Equal(before[i], after[i]);
        if (stop == TenantRecoveryRetryPreparationPhase.EvidenceVerified) Assert.Equal(before, after);
        else
        {
            Assert.False(current.Current.DestinationExists); Assert.True(current.Current.StagedFilesMatch);
            if (!cancel && stop == TenantRecoveryRetryPreparationPhase.FilesQuarantined)
            {
                Assert.True(current.RootLeasePresent);
                await PreparePendingRetry(exporter, package, target, current);
            }
            else Assert.False(current.RootLeasePresent);
            current = await ReadEvidence(exporter, package, target, "restore-" + target.A.ToString("N"));
            await CompleteRetryArchive(exporter, package, target, current);
        }
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyRetryPreparationBeforeLeaseMoveLeavesAlreadyStagedEvidenceUnchanged(bool cancel)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, true, true, TenantRecoveryRetryPhase.FilesQuarantined);
        var before = await EvidenceDigests(source, target);
        using var cancellation = new CancellationTokenSource();
        Task Run() => PreparePendingRetry(exporter, package, target, reviewed, progress: new EarlyRetryAction(phase =>
        {
            if (phase != TenantRecoveryRetryPreparationPhase.FilesQuarantined) return;
            if (cancel) cancellation.Cancel(); else throw new IOException("synthetic checkpoint before lease move");
        }), ct: cancellation.Token);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else await Error("RESTORE_RETRY_PENDING_PREPARATION_FAILED", Run);
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.True(File.Exists(Path.Combine(target.Work, target.A.ToString("N") + ".lock")));
        await PreparePendingRetry(exporter, package, target, reviewed);
    }

    private sealed class EarlyRetryAction(Action<TenantRecoveryRetryPreparationPhase> action) : IProgress<TenantRecoveryRetryPreparationPhase>
    {
        public void Report(TenantRecoveryRetryPreparationPhase value) => action(value);
    }

    private static async Task<TenantRecoveryRetryPreparationReport> PreparePendingRetry(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, TenantRecoveryEvidenceReport reviewed,
        bool offline = true, bool decision = true, IProgress<TenantRecoveryRetryPreparationPhase>? progress = null, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.PreparePendingRetryArchiveAsync(target.Db, stream, target.Uploads, target.Work,
            reviewed.ReceiptSha256, reviewed.JournalSha256, offline, decision, progress, ct);
    }
}
