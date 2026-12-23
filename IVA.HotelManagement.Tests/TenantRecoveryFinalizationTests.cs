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
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExplicitFinalizationArchivesAuthenticatedCommittedEvidenceWithoutChangingDataFilesOrEnablingReplay()
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceData = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var protectedData = await target.Digest(excludeRestoredBusiness: true);
        await using (var interrupted = target.Context(source.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var uploads = FilesDigest(target.Uploads);
        var keys = FilesDigest(Path.Combine(target.Root, "keys"));
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        var lease = Path.Combine(target.Work, source.A.ToString("N") + ".lock");
        await File.WriteAllTextAsync(lease, "synthetic-stale-lease");
        var result = await FinalizeRestore(exporter, package, target);
        Assert.True(result.CommittedResultArchived);
        Assert.False(result.TenantActivated || result.RetryEnabled || result.ProductionAccepted || result.CrashRecoveryAccepted);
        Assert.Equal(TenantRestoreObservedState.CommittedDataAndFilesMatch, result.Observed.State);
        Assert.Matches("^resolved-" + source.A.ToString("N") + "-[0-9a-f]{32}$", result.ArchiveId);
        var archive = Path.Combine(target.Work, result.ArchiveId);
        Assert.False(Directory.Exists(Path.GetDirectoryName(JournalPath(target))));
        Assert.Equal(journal, await File.ReadAllBytesAsync(Path.Combine(archive, "journal.json")));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(journal)), result.JournalSha256);
        var receiptBytes = await File.ReadAllBytesAsync(Path.Combine(archive, "finalization.json"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(receiptBytes)), result.ReceiptSha256);
        using var envelope = JsonDocument.Parse(receiptBytes);
        var protectedReceipt = envelope.RootElement.GetProperty("Protected").GetBytesFromBase64();
        var protector = source.Provider.CreateProtector("IVA.TenantRecovery.OfflineFinalization.v1", source.A.ToString("N"));
        using var receipt = JsonDocument.Parse(protector.Unprotect(protectedReceipt));
        Assert.Equal(result.ArchiveId, receipt.RootElement.GetProperty("ArchiveId").GetString());
        Assert.Equal(result.JournalSha256, receipt.RootElement.GetProperty("JournalSha256").GetString());
        Assert.Equal("CommittedDataAndFilesMatch", receipt.RootElement.GetProperty("Decision").GetString());
        Assert.Equal(source.A, receipt.RootElement.GetProperty("Journal").GetProperty("TenantId").GetGuid());
        protectedReceipt[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => protector.Unprotect(protectedReceipt));
        Assert.Equal(2, Directory.EnumerateFiles(archive).Count());
        Assert.Equal("synthetic-stale-lease", await File.ReadAllTextAsync(lease));
        var work = FilesDigest(target.Work);
        await Error("RESTORE_JOURNAL_REQUIRED", () => FinalizeRestore(exporter, package, target));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(protectedData, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(keys, FilesDigest(Path.Combine(target.Root, "keys")));
        Assert.Equal(sourceData, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        var recaptured = await exporter.CaptureOfflineCopyAsync(target.Db, target.Uploads, true);
        foreach (var table in package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships"))
            Assert.Equal(table, recaptured.Report.Tables.Single(t => t.Table == table.Table));
        Assert.Equal(package.Report.FilesSha256, recaptured.Report.FilesSha256);
        Assert.Equal(package.Report.LedgerTotalTry, recaptured.Report.LedgerTotalTry);
        Assert.Equal(package.Report.PaymentAmounts, recaptured.Report.PaymentAmounts);
        Assert.Equal(package.Report.RefundAmounts, recaptured.Report.RefundAmounts);
        var evidence = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-finalization", "committed.json");
        Directory.CreateDirectory(Path.GetDirectoryName(evidence)!);
        await File.WriteAllTextAsync(evidence, JsonSerializer.Serialize(new
        {
            format = "iva-tenant-offline-finalization-v1", measuredAtUtc = DateTime.UtcNow,
            syntheticDataOnly = true, businessTables = result.Observed.BusinessTables, businessRows = 17, files = 2,
            revalidatedUnderInspectionLocks = true, originalJournalPreserved = true, authenticatedReceiptVerified = true,
            sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true, replayRejected = true,
            result.CommittedResultArchived, result.TenantActivated, result.RetryEnabled,
            result.ProductionAccepted, result.CrashRecoveryAccepted,
            actualFinalizerProcessCrashTested = false, emptyDataRetryResolutionImplemented = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("row", "RESTORE_COMMITTED_MATCH_REQUIRED")]
    [InlineData("file", "RESTORE_COMMITTED_MATCH_REQUIRED")]
    [InlineData("empty", "RESTORE_COMMITTED_MATCH_REQUIRED")]
    [InlineData("receipt", "RESTORE_JOURNAL_INCOMPLETE")]
    [InlineData("active", "TARGET_NOT_QUARANTINED")]
    [InlineData("package", "RESTORE_JOURNAL_MISMATCH")]
    [InlineData("offline", "OFFLINE_ACKNOWLEDGEMENT_REQUIRED")]
    [InlineData("decision", "COMMITTED_RESULT_ACKNOWLEDGEMENT_REQUIRED")]
    public async Task FinalizationRevalidatesInsteadOfTrustingEarlierInspectionAndPreservesConflictingEvidence(string scenario, string code)
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var interrupted = target.Context(source.A, new InterruptCommit(scenario == "empty", target.ConnectionString)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        Assert.Equal(scenario == "empty" ? TenantRestoreObservedState.EmptyDataWithPublishedFiles : TenantRestoreObservedState.CommittedDataAndFilesMatch,
            (await Inspect(exporter, package, target)).State);
        switch (scenario)
        {
            case "row": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic-changed' WHERE \"TenantId\"={0}", source.A); break;
            case "file": await File.AppendAllTextAsync(Directory.EnumerateFiles(target.TenantFiles, "*", SearchOption.AllDirectories).First(), "synthetic-changed"); break;
            case "receipt": await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(JournalPath(target))!, "finalization.json"), "synthetic-partial-write"); break;
            case "active": await target.Db.Database.ExecuteSqlRawAsync("UPDATE \"Tenants\" SET \"IsActive\"=TRUE WHERE \"Id\"={0}", source.A); break;
            case "package":
                await source.Db.Database.ExecuteSqlRawAsync("UPDATE \"Rooms\" SET \"Name\"='synthetic-new-snapshot'");
                package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
                break;
        }
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var uploads = FilesDigest(target.Uploads);
        var work = FilesDigest(target.Work);
        await Error(code, () => FinalizeRestore(exporter, package, target, offline: scenario != "offline", acknowledge: scenario != "decision"));
        Assert.Equal(before, await target.Digest());
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(uploads, FilesDigest(target.Uploads));
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Empty(Directory.EnumerateDirectories(target.Work, "resolved-*"));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FinalizationHonorsCancellationAndSessionLockWithoutWritingEvidence()
    {
        await using var source = await CreateFixture();
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var interrupted = target.Context(source.A, new InterruptCommit(false)))
            await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, interrupted));
        var before = await target.Digest();
        var work = FilesDigest(target.Work);
        var uploads = FilesDigest(target.Uploads);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FinalizeRestore(exporter, package, target, ct: cancelled.Token));
        await using var holder = new NpgsqlConnection(target.ConnectionString);
        await holder.OpenAsync();
        var key = BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", holder);
        command.Parameters.AddWithValue("key", key);
        await command.ExecuteNonQueryAsync();
        try { await Error("RESTORE_BUSY_OR_INTERRUPTED", () => FinalizeRestore(exporter, package, target)); }
        finally
        {
            command.CommandText = "SELECT pg_advisory_unlock(@key)";
            Assert.Equal(true, await command.ExecuteScalarAsync());
        }
        Assert.Equal(before, await target.Digest());
        Assert.Equal(work, FilesDigest(target.Work));
        Assert.Equal(uploads, FilesDigest(target.Uploads));
    }

    private static async Task<TenantRecoveryFinalizationReport> FinalizeRestore(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, bool offline = true, bool acknowledge = true, CancellationToken ct = default)
    {
        using var stream = new MemoryStream();
        await package.WriteToAsync(stream);
        stream.Position = 0;
        return await exporter.FinalizeCommittedOfflineCopyAsync(target.Db, stream, target.Uploads, target.Work, offline, acknowledge, ct);
    }
}
