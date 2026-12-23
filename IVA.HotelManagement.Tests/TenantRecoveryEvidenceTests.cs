using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryRetryPhase.DecisionRecorded)]
    [InlineData(TenantRecoveryRetryPhase.FilesQuarantined)]
    [InlineData(TenantRecoveryRetryPhase.LeaseArchived)]
    [InlineData(TenantRecoveryRetryPhase.EvidenceArchived)]
    public async Task EvidenceReaderVerifiesPartialAndCompleteRetryWithoutResumingAndSeparatesHistoryFromLaterRestore(TenantRecoveryRetryPhase point)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        await File.WriteAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        var complete = point == TenantRecoveryRetryPhase.EvidenceArchived;
        await Error(complete ? "RESTORE_RETRY_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_RETRY_PREPARATION_FAILED",
            () => PrepareRetry(exporter, package, target, new RetryAction(phase => { if (phase == point) throw new IOException("synthetic checkpoint"); })));
        var id = complete ? Path.GetFileName(Directory.EnumerateDirectories(target.Work, "retry-*").Single()) : "restore-" + source.A.ToString("N");
        var before = await EvidenceDigests(source, target);
        var report = await ReadEvidence(exporter, package, target, id);
        Assert.Equal(TenantRecoveryEvidenceKind.Retry, report.Kind);
        Assert.Equal(complete ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, report.State);
        Assert.Equal(complete, report.CompletedArchive);
        Assert.Equal(point is TenantRecoveryRetryPhase.DecisionRecorded or TenantRecoveryRetryPhase.FilesQuarantined, report.RootLeasePresent);
        Assert.Equal(point is TenantRecoveryRetryPhase.LeaseArchived or TenantRecoveryRetryPhase.EvidenceArchived, report.ArchivedLeasePresent);
        Assert.True(report.ReceiptAuthenticated && report.EvidenceFilesMatch && report.ReadOnly && report.RequiresOperatorReview && report.Current.DataEmpty);
        Assert.False(report.Current.DataMatchesPackage || report.AutomaticResumeAllowed || report.OtherOperationPresent || report.ProductionAccepted || report.CrashRecoveryAccepted);
        Assert.Equal(nameof(TenantRestoreObservedState.EmptyDataWithPublishedFiles), report.RecordedDecision);
        Assert.Equal(before, await EvidenceDigests(source, target));
        if (!complete)
        {
            await Error("RESTORE_JOURNAL_INCOMPLETE", () => Inspect(exporter, package, target));
            await Error("RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
            Assert.Equal(before, await EvidenceDigests(source, target));
        }
        else
        {
            Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
            await AssertRetriedContent(source, target, exporter, package);
            var afterRestore = await EvidenceDigests(source, target);
            var after = await ReadEvidence(exporter, package, target, id);
            Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, after.State);
            Assert.True(after.Current.DataMatchesPackage && after.Current.PublishedFilesMatch && after.Current.StagedFilesMatch);
            Assert.False(after.Current.DataEmpty);
            Assert.Equal(report.RecordedDecision, after.RecordedDecision);
            Assert.Equal(report.ReceiptSha256, after.ReceiptSha256);
            Assert.Equal(afterRestore, await EvidenceDigests(source, target));
        }
        await WriteEvidenceSummary("retry-" + point, report, complete);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvidenceReaderVerifiesFinalizationBeforeAndAfterArchiveRenameWithoutChangingCommittedResult(bool pending)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var context = target.Context(source.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, context));
        await File.WriteAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        var finalized = await FinalizeRestore(exporter, package, target);
        var id = pending ? "restore-" + source.A.ToString("N") : finalized.ArchiveId;
        // Synthetic pre-rename layout, not a claim of an actual finalizer process/power failure.
        if (pending) Directory.Move(Path.Combine(target.Work, finalized.ArchiveId), Path.Combine(target.Work, id));
        var before = await EvidenceDigests(source, target);
        var report = await ReadEvidence(exporter, package, target, id);
        Assert.Equal(TenantRecoveryEvidenceKind.Finalization, report.Kind);
        Assert.Equal(pending ? TenantRecoveryEvidenceState.PendingArchiveVerified : TenantRecoveryEvidenceState.CompletedArchiveVerified, report.State);
        Assert.Equal(finalized.ArchiveId, report.ArchiveId);
        Assert.Equal(finalized.ReceiptSha256, report.ReceiptSha256);
        Assert.Equal(finalized.JournalSha256, report.JournalSha256);
        Assert.True(report.Current.DataMatchesPackage && report.Current.PublishedFilesMatch && report.EvidenceFilesMatch && report.RootLeasePresent);
        Assert.False(report.ArchivedLeasePresent || report.AutomaticResumeAllowed || report.Current.StageExists);
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        if (pending) await Error("RESTORE_JOURNAL_INCOMPLETE", () => FinalizeRestore(exporter, package, target));
        Assert.Equal(before, await EvidenceDigests(source, target));
        await WriteEvidenceSummary("finalization-" + pending, report, false);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("tamper", "RESTORE_RECEIPT_INVALID")]
    [InlineData("truncated", "RESTORE_EVIDENCE_INSPECTION_FAILED")]
    [InlineData("oversized", "RESTORE_RECEIPT_INVALID")]
    [InlineData("version", "RESTORE_RECEIPT_VERSION_UNSUPPORTED")]
    [InlineData("journal", "RESTORE_RECEIPT_MISMATCH")]
    [InlineData("decision", "RESTORE_RECEIPT_INVALID")]
    [InlineData("receipt-journal", "RESTORE_RECEIPT_MISMATCH")]
    [InlineData("directory-name", "RESTORE_RECEIPT_MISMATCH")]
    [InlineData("foreign-tenant", "RESTORE_EVIDENCE_ID_INVALID")]
    [InlineData("traversal", "RESTORE_EVIDENCE_ID_INVALID")]
    [InlineData("package", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("uploads-root", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("unknown-entry", "RESTORE_EVIDENCE_INCOMPLETE")]
    [InlineData("two-receipts", "RESTORE_EVIDENCE_INCOMPLETE")]
    [InlineData("receipt-directory", "RESTORE_RECEIPT_INVALID")]
    [InlineData("lease-directory", "RESTORE_LEASE_INVALID")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    public async Task EvidenceReaderRejectsUntrustedOrMismatchedMetadataWithoutWriting(string scenario, string code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        var prepared = await PrepareRetry(exporter, package, target);
        var id = prepared.ArchiveId;
        var archive = Path.Combine(target.Work, id);
        var receiptPath = Path.Combine(archive, "retry.json");
        switch (scenario)
        {
            case "tamper":
                await RewriteReceipt(receiptPath, source, root => root, tamper: true); break;
            case "truncated": await File.WriteAllTextAsync(receiptPath, "{"); break;
            case "oversized": await File.WriteAllBytesAsync(receiptPath, new byte[16385]); break;
            case "version": await File.WriteAllTextAsync(receiptPath, "{\"Version\":2}"); break;
            case "journal": await File.AppendAllTextAsync(Path.Combine(archive, "journal.json"), " "); break;
            case "decision": await RewriteReceipt(receiptPath, source, root => { root["ObservedState"] = "CommittedDataAndFilesMatch"; return root; }); break;
            case "receipt-journal": await RewriteReceipt(receiptPath, source, root => { root["Journal"]!["Phase"] = "publishing"; return root; }); break;
            case "directory-name":
                id = "retry-" + source.A.ToString("N") + "-" + Guid.NewGuid().ToString("N");
                Directory.Move(archive, Path.Combine(target.Work, id)); break;
            case "foreign-tenant": id = "retry-" + source.B.ToString("N") + "-" + Guid.NewGuid().ToString("N"); break;
            case "traversal": id = "../" + id; break;
            case "package":
                await source.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic changed snapshot'");
                package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true); break;
            case "unknown-entry": await File.WriteAllTextAsync(Path.Combine(archive, "journal.next"), "synthetic incomplete write"); break;
            case "two-receipts": await File.WriteAllTextAsync(Path.Combine(archive, "finalization.json"), "{}"); break;
            case "receipt-directory": File.Delete(receiptPath); Directory.CreateDirectory(receiptPath); break;
            case "lease-directory": Directory.CreateDirectory(Path.Combine(archive, "previous-lease")); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
        }
        var before = await EvidenceDigests(source, target);
        await Error(code, () => ReadEvidence(exporter, package, target, id, uploads: scenario == "uploads-root" ? Path.Combine(target.Root, "other-uploads") : null,
            offline: scenario != "offline"));
        Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row")]
    [InlineData("archive-file")]
    [InlineData("published-file")]
    [InlineData("other-operation")]
    [InlineData("lease-conflict")]
    public async Task EvidenceReaderKeepsConflictingCurrentDataAndHistoricalEvidenceForManualReview(string scenario)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, false);
        var prepared = await PrepareRetry(exporter, package, target);
        if (scenario == "row" || scenario == "published-file")
        {
            await Restore(exporter, package, target);
            if (scenario == "row") await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic mismatch' WHERE \"TenantId\"={0}", source.A);
            else await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic mismatch");
        }
        if (scenario == "archive-file")
            await File.AppendAllTextAsync(Directory.EnumerateFiles(Path.Combine(target.Work, prepared.ArchiveId, "files"), "*", SearchOption.AllDirectories).First(), "synthetic mismatch");
        if (scenario == "other-operation") Directory.CreateDirectory(Path.GetDirectoryName(JournalPath(target))!);
        if (scenario == "lease-conflict")
        {
            await File.WriteAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), "SYNTHETIC-ROOT-LEASE");
            await File.WriteAllTextAsync(Path.Combine(target.Work, prepared.ArchiveId, "previous-lease"), "SYNTHETIC-ARCHIVED-LEASE");
        }
        var before = await EvidenceDigests(source, target);
        var report = await ReadEvidence(exporter, package, target, prepared.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.ManualReviewRequired, report.State);
        Assert.True(report.ReceiptAuthenticated && report.RequiresOperatorReview);
        Assert.Equal(scenario == "other-operation", report.OtherOperationPresent);
        Assert.Equal(scenario != "archive-file", report.EvidenceFilesMatch);
        Assert.False(report.AutomaticResumeAllowed);
        Assert.Equal(before, await EvidenceDigests(source, target));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task EvidenceReaderRejectsActiveLeaseAndSessionLockAndCancellationWithoutChangingEvidence()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await InterruptForRetry(exporter, package, target, true);
        var prepared = await PrepareRetry(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadEvidence(exporter, package, target, prepared.ArchiveId, ct: cancelled.Token));
        }
        var leasePath = Path.Combine(target.Work, source.A.ToString("N") + ".lock");
        using (var lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => ReadEvidence(exporter, package, target, prepared.ArchiveId));
        await using var holder = new NpgsqlConnection(target.ConnectionString); await holder.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
        command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
        await command.ExecuteNonQueryAsync();
        try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => ReadEvidence(exporter, package, target, prepared.ArchiveId)); }
        finally { command.CommandText = "SELECT pg_advisory_unlock(@key)"; Assert.Equal(true, await command.ExecuteScalarAsync()); }
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, (await ReadEvidence(exporter, package, target, prepared.ArchiveId)).State);
        Assert.Equal(before, await EvidenceDigests(source, target));
    }

    private static async Task<TenantRecoveryEvidenceReport> ReadEvidence(TenantRecoveryExport exporter, TenantRecoveryPackage package,
        RestoreTarget target, string id, string? uploads = null, bool offline = true, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.InspectOfflineEvidenceAsync(target.Db, stream, uploads ?? target.Uploads, target.Work, id, offline, ct);
    }

    private static async Task<string[]> EvidenceDigests(Fixture source, RestoreTarget target) =>
        [await source.DatabaseDigest(), FilesDigest(source.Uploads), await target.Digest(), await target.SequenceDigest(),
            FilesDigest(target.Uploads), FilesDigest(target.Work), FilesDigest(Path.Combine(target.Root, "keys"))];

    private static async Task RewriteReceipt(string path, Fixture source,
        Func<System.Text.Json.Nodes.JsonObject, System.Text.Json.Nodes.JsonObject> rewrite, bool tamper = false)
    {
        using var envelope = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        var bytes = envelope.RootElement.GetProperty("Protected").GetBytesFromBase64();
        var protector = source.Provider.CreateProtector("IVA.TenantRecovery.OfflineRetry.v1", source.A.ToString("N"));
        if (tamper) bytes[^1] ^= 1;
        else
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(protector.Unprotect(bytes))!.AsObject();
            bytes = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(rewrite(root)));
        }
        await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Protected = bytes }));
    }

    private static async Task WriteEvidenceSummary(string name, TenantRecoveryEvidenceReport report, bool laterRestore)
    {
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-evidence"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-evidence-inspection-v1", measuredAtUtc = DateTime.UtcNow, syntheticDataOnly = true,
            kind = report.Kind.ToString(), state = report.State.ToString(), report.CompletedArchive,
            businessTables = report.Current.BusinessTables, businessRows = 17, files = 2,
            report.ReceiptAuthenticated, report.EvidenceFilesMatch, report.ReadOnly, report.AutomaticResumeAllowed,
            sourceOtherTenantIdentitySequencesFilesAndKeysUnchanged = true, laterRestoreComparedSeparatelyFromHistoricalDecision = laterRestore,
            actualFinalizerProcessCrashTested = false, report.ProductionAccepted, report.CrashRecoveryAccepted
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
