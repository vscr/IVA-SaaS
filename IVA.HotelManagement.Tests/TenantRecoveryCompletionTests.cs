using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingFinalizationCompletionPreservesOriginalDecisionDataFilesAndReplayBoundary(bool leasePresent)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target, leasePresent);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        var evidenceBytes = FilesDigest(operation);
        var before = await EvidenceDigests(source, target);
        var completed = await CompletePending(exporter, package, target, reviewed);
        Assert.True(completed.PendingFinalizationCompleted && completed.OriginalEvidencePreserved);
        Assert.False(completed.TenantActivated || completed.RestoreStarted || completed.ProductionAccepted);
        Assert.Equal(reviewed.ArchiveId, completed.ArchiveId);
        Assert.Equal(reviewed.JournalSha256, completed.JournalSha256); Assert.Equal(reviewed.ReceiptSha256, completed.ReceiptSha256);
        Assert.False(Directory.Exists(operation));
        Assert.Equal(evidenceBytes, FilesDigest(Path.Combine(target.Work, completed.ArchiveId)));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], after[i]);
        var archived = await ReadEvidence(exporter, package, target, completed.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, archived.State);
        Assert.Equal(leasePresent, archived.RootLeasePresent);
        Assert.Equal(reviewed.RecordedAtUtc, archived.RecordedAtUtc);
        await Error("RESTORE_JOURNAL_REQUIRED", () => CompletePending(exporter, package, target, reviewed));
        await Error("RESTORE_JOURNAL_REQUIRED", () => FinalizeRestore(exporter, package, target));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(after, await EvidenceDigests(source, target));
        await CompletionSummary("core-" + leasePresent, new
        {
            syntheticDataOnly = true, originalDecisionJournalReceiptAndTimePreserved = true,
            sourceTargetOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            reexportRowsFilesReservationLedgerPaymentAndRefundTotalsReconciled = true,
            staleLeasePreserved = leasePresent, businessTables = archived.Current.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, normalReplayRejected = true, automaticResumeImplemented = false, productionAccepted = false
        });
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", "RESTORE_COMPLETION_MATCH_REQUIRED")]
    [InlineData("file", "RESTORE_COMPLETION_MATCH_REQUIRED")]
    [InlineData("receipt-changed", "RESTORE_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("review-changed", "RESTORE_COMPLETION_EVIDENCE_CHANGED")]
    [InlineData("retry", "RESTORE_COMPLETION_MATCH_REQUIRED")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "RESTORE_COMPLETION_ACKNOWLEDGEMENT_REQUIRED")]
    public async Task PendingFinalizationCompletionRejectsChangedOrUnsupportedResultWithoutMovingEvidence(string scenario, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        TenantRecoveryEvidenceReport reviewed;
        if (scenario == "retry")
        {
            await InterruptForRetry(exporter, package, target, false);
            await Error("RESTORE_RETRY_PREPARATION_FAILED", () => PrepareRetry(exporter, package, target,
                new RetryAction(phase => { if (phase == TenantRecoveryRetryPhase.DecisionRecorded) throw new IOException("synthetic stop"); })));
            reviewed = await ReadEvidence(exporter, package, target, "restore-" + source.A.ToString("N"));
        }
        else reviewed = await PendingCompletion(exporter, package, target);
        switch (scenario)
        {
            case "row": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='SYNTHETIC-CHANGED' WHERE \"TenantId\"={0}", source.A); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic change"); break;
            case "receipt-changed": await File.AppendAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "finalization.json"), " "); break;
            case "review-changed": reviewed = reviewed with { JournalSha256 = new string('0', 64) }; break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
        }
        var before = await EvidenceDigests(source, target);
        await Error(code, () => CompletePending(exporter, package, target, reviewed, scenario != "offline", scenario != "decision"));
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Empty(Directory.EnumerateDirectories(target.Work, "resolved-*"));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PendingFinalizationCompletionHonorsCancellationAndBothExistingLocks()
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompletePending(exporter, package, target, reviewed, ct: cancelled.Token));
        using (var holder = new FileStream(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), FileMode.Open, FileAccess.Read, FileShare.None))
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => CompletePending(exporter, package, target, reviewed));
        await using (var holder = new Npgsql.NpgsqlConnection(target.ConnectionString))
        {
            await holder.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
            command.Parameters.AddWithValue("key", BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(source.A.ToByteArray()), 0));
            await command.ExecuteNonQueryAsync();
            try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => CompletePending(exporter, package, target, reviewed)); }
            finally { command.CommandText = "SELECT pg_advisory_unlock(@key)"; Assert.Equal(true, await command.ExecuteScalarAsync()); }
        }
        Assert.Equal(before, await EvidenceDigests(source, target));
    }

    private static async Task<TenantRecoveryEvidenceReport> PendingCompletion(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, bool lease = true)
    {
        await using (var context = target.Context(target.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, context));
        if (lease) await File.WriteAllTextAsync(Path.Combine(target.Work, target.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        await Error("RESTORE_FINALIZATION_FAILED", () => exporter.FinalizeCommittedOfflineCopyAsync(target.Db, stream, target.Uploads,
            target.Work, true, true, new FinalizationAction(phase => { if (phase == TenantRecoveryFinalizationPhase.DecisionRecorded) throw new IOException("synthetic stop before rename"); })));
        return await ReadEvidence(exporter, package, target, "restore-" + target.A.ToString("N"));
    }

    private static async Task<TenantRecoveryCompletionReport> CompletePending(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, TenantRecoveryEvidenceReport reviewed,
        bool offline = true, bool decision = true, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.CompletePendingFinalizationAsync(target.Db, stream, target.Uploads, target.Work,
            reviewed.ReceiptSha256, reviewed.JournalSha256, offline, decision, ct);
    }

    private static async Task CompletionSummary(string name, object result)
    {
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-completion"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-pending-finalization-completion-v1", measuredAtUtc = DateTime.UtcNow, name, result
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
