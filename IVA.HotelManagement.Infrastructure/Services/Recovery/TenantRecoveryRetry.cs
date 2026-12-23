using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRecoveryRetryPhase { DecisionRecorded, FilesQuarantined, LeaseArchived, EvidenceArchived }

public sealed record TenantRecoveryRetryReport(string ArchiveId, string JournalSha256, string ReceiptSha256,
    TenantRecoveryInspectionReport Observed)
{
    public bool RecoveryBlockArchived => true;
    public bool NormalRestoreChecksRequired => true;
    public bool RequiresOperatorReview => true;
    public bool RestoreAutomaticallyStarted => false;
    public bool TenantActivated => false;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Prepares an explicit normal restore retry only after revalidating EMPTY business data and
    /// exact staged/published files in a different disposable offline DB. All writers must stay
    /// stopped. Preserves files, journal and any stale lease in a private same-volume archive.
    /// Partial resolutions remain blocked; no SQL writes, evidence deletion or automatic restore.
    /// </summary>
    public async Task<TenantRecoveryRetryReport> PrepareInterruptedOfflineRetryAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        bool emptyResultRetryAcknowledged, IProgress<TenantRecoveryRetryPhase>? progress = null, CancellationToken ct = default)
    {
        var archived = false;
        try
        {
            Require(emptyResultRetryAcknowledged, "EMPTY_RESULT_RETRY_ACKNOWLEDGEMENT_REQUIRED");
            TenantRecoveryRetryReport? result = null;
            await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
                offlineCopyAcknowledged, async (observed, inspected) =>
                {
                    Require(observed.State is TenantRestoreObservedState.EmptyDataWithPublishedFiles
                        or TenantRestoreObservedState.EmptyDataWithStagedFiles, "RESTORE_EMPTY_MATCH_REQUIRED");
                    var operation = inspected.Path;
                    var journal = inspected.Journal;
                    var archiveId = "retry-" + journal.TenantId.ToString("N") + "-" + Guid.NewGuid().ToString("N");
                    var archive = Path.Combine(Path.GetDirectoryName(operation)!, archiveId);
                    var destination = Path.Combine(Path.GetFullPath(uploadsRoot), "tenants", journal.TenantId.ToString("N"));
                    var stage = Path.Combine(operation, "files");
                    CheckAncestors(archive);
                    Require(!Directory.Exists(archive) && !File.Exists(archive), "RESTORE_ARCHIVE_EXISTS");
                    if (observed.DestinationExists)
                    {
                        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        Require(string.Equals(Path.GetPathRoot(destination), Path.GetPathRoot(stage), comparison),
                            "RESTORE_SAME_VOLUME_REQUIRED");
                    }
                    var journalHash = Hash(await File.ReadAllBytesAsync(Path.Combine(operation, "journal.json"), ct));
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        Version = 1,
                        Protected = protection.CreateProtector("IVA.TenantRecovery.OfflineRetry.v1", journal.TenantId.ToString("N"))
                            .Protect(JsonSerializer.SerializeToUtf8Bytes(new RetryReceipt(1, journal, journalHash, archiveId,
                                observed.State.ToString(), DateTimeOffset.UtcNow)))
                    });
                    ct.ThrowIfCancellationRequested();
                    // From this first write onwards cancellation cannot rewind filesystem moves.
                    // A partial receipt is itself a fail-closed marker; never overwrite or remove it.
                    using (var stream = new FileStream(Path.Combine(operation, "retry.json"), FileMode.CreateNew,
                        FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes);
                        stream.Flush(flushToDisk: true);
                    }
                    progress?.Report(TenantRecoveryRetryPhase.DecisionRecorded);
                    if (observed.DestinationExists) Directory.Move(destination, stage);
                    progress?.Report(TenantRecoveryRetryPhase.FilesQuarantined);
                    inspected.ArchiveLease();
                    progress?.Report(TenantRecoveryRetryPhase.LeaseArchived);
                    // Last mutation: only a complete archive removes the operation that blocks replay.
                    // Across-volume rename failure stays blocked; there is no copy/delete fallback.
                    Directory.Move(operation, archive);
                    archived = true;
                    result = new(archiveId, journalHash, Hash(bytes), observed);
                    progress?.Report(TenantRecoveryRetryPhase.EvidenceArchived);
                }, "RESTORE_RETRY_PREPARATION_FAILED", ct);
            return result!;
        }
        catch (OperationCanceledException) when (!archived) { throw; }
        catch (TenantRecoveryException) when (!archived) { throw; }
        catch { throw new TenantRecoveryException(archived ? "RESTORE_RETRY_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_RETRY_PREPARATION_FAILED"); }
    }

    private sealed record RetryReceipt(int Version, RestoreJournal Journal, string JournalSha256,
        string ArchiveId, string ObservedState, DateTimeOffset PreparedAtUtc);
}
