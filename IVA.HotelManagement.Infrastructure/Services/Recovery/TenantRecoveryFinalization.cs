using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRecoveryFinalizationPhase { DecisionRecorded, EvidenceArchived }

public sealed record TenantRecoveryFinalizationReport(string ArchiveId, string JournalSha256,
    string ReceiptSha256, TenantRecoveryInspectionReport Observed)
{
    public bool CommittedResultArchived => true;
    public bool TenantActivated => false;
    public bool RetryEnabled => false;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Explicit operator finalization of a matching committed restore in a disposable offline DB.
    /// All writers must stay stopped. Revalidates the package, quarantine, schema, dependencies,
    /// rows and files under the inspection locks, then archives evidence without deleting it.
    /// Does not resolve empty/partial data, enable retries or activate the tenant.
    /// </summary>
    public Task<TenantRecoveryFinalizationReport> FinalizeCommittedOfflineCopyAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        bool committedResultAcknowledged, CancellationToken ct = default)
        => FinalizeCommittedOfflineCopyAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
            offlineCopyAcknowledged, committedResultAcknowledged, null, ct);

    public async Task<TenantRecoveryFinalizationReport> FinalizeCommittedOfflineCopyAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        bool committedResultAcknowledged, IProgress<TenantRecoveryFinalizationPhase>? progress, CancellationToken ct = default)
    {
        var archived = false;
        try
        {
            Require(committedResultAcknowledged, "COMMITTED_RESULT_ACKNOWLEDGEMENT_REQUIRED");
            TenantRecoveryFinalizationReport? result = null;
            await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
                offlineCopyAcknowledged, async (observed, inspected) =>
                {
                    var operation = inspected.Path;
                    var journal = inspected.Journal;
                    Require(observed.State == TenantRestoreObservedState.CommittedDataAndFilesMatch,
                        "RESTORE_COMMITTED_MATCH_REQUIRED");
                    var archiveId = "resolved-" + journal.TenantId.ToString("N") + "-" + Guid.NewGuid().ToString("N");
                    var archive = Path.Combine(Path.GetDirectoryName(operation)!, archiveId);
                    CheckAncestors(archive);
                    Require(!Directory.Exists(archive) && !File.Exists(archive), "RESTORE_ARCHIVE_EXISTS");
                    var journalHash = Hash(await File.ReadAllBytesAsync(Path.Combine(operation, "journal.json"), ct));
                    var receipt = new FinalizationReceipt(1, journal, journalHash, archiveId,
                        "CommittedDataAndFilesMatch", DateTimeOffset.UtcNow);
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        Version = 1,
                        Protected = protection.CreateProtector("IVA.TenantRecovery.OfflineFinalization.v1",
                            journal.TenantId.ToString("N")).Protect(JsonSerializer.SerializeToUtf8Bytes(receipt))
                    });
                    ct.ThrowIfCancellationRequested();
                    // From the first write onwards finish these bounded local operations without
                    // cancellation. Any I/O failure leaves evidence in place and blocks inspection
                    // and replay; never delete a receipt, journal or uploaded file to "repair" it.
                    using (var stream = new FileStream(Path.Combine(operation, "finalization.json"),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }
                    progress?.Report(TenantRecoveryFinalizationPhase.DecisionRecorded);
                    // Same-parent rename: never copy/delete across volumes or overwrite an archive.
                    Directory.Move(operation, archive);
                    archived = true;
                    result = new(archiveId, journalHash, Hash(bytes), observed);
                    progress?.Report(TenantRecoveryFinalizationPhase.EvidenceArchived);
                }, "RESTORE_FINALIZATION_FAILED", ct);
            return result!;
        }
        catch (OperationCanceledException) when (!archived) { throw; }
        catch (TenantRecoveryException) when (!archived) { throw; }
        catch { throw new TenantRecoveryException(archived ? "RESTORE_FINALIZATION_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_FINALIZATION_FAILED"); }
    }

    private sealed record FinalizationReceipt(int Version, RestoreJournal Journal, string JournalSha256,
        string ArchiveId, string Decision, DateTimeOffset FinalizedAtUtc);
}
