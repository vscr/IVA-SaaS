using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRecoveryRetryPreparationPhase { EvidenceVerified, FilesQuarantined, LeaseArchived }

public sealed record TenantRecoveryRetryPreparationReport(string ArchiveId, string JournalSha256, string ReceiptSha256)
{
    public bool PendingRetryArchivePrepared => true;
    public bool OriginalEvidencePreserved => true;
    public bool SeparateArchiveCompletionRequired => true;
    public bool ArchiveCompleted => false;
    public bool RestoreStarted => false;
    public bool TenantActivated => false;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Finishes only file quarantine and stale lease archival for an authenticated partial retry.
    /// All writers must remain stopped. Revalidates empty SQL and exact files under the existing
    /// session/lease locks; preserves the original decision, journal and file bytes. Never archives
    /// the operation, writes SQL, activates a tenant or starts a restore. Caller authorization is
    /// separate. The existing final-rename API and its operator permissions remain unchanged.
    /// </summary>
    public async Task<TenantRecoveryRetryPreparationReport> PreparePendingRetryArchiveAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, string reviewedReceiptSha256,
        string reviewedJournalSha256, bool offlineCopyAcknowledged, bool preparationAcknowledged,
        IProgress<TenantRecoveryRetryPreparationPhase>? progress = null, CancellationToken ct = default)
    {
        var moved = false;
        try
        {
            Require(preparationAcknowledged, "RESTORE_RETRY_PREPARATION_ACKNOWLEDGEMENT_REQUIRED");
            Require(IsReviewedHash(reviewedReceiptSha256) && IsReviewedHash(reviewedJournalSha256),
                "RESTORE_RETRY_PREPARATION_REVIEW_REQUIRED");
            var selection = new EvidenceSelection("restore-" + target.CurrentTenantId.ToString("N")) { PreparePendingRetryArchive = true };
            TenantRecoveryRetryPreparationReport? result = null;
            await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
                offlineCopyAcknowledged, (current, inspected) =>
                {
                    var evidence = DescribeEvidence(current, selection.Metadata!);
                    Require(evidence.Kind == TenantRecoveryEvidenceKind.Retry && !evidence.CompletedArchive
                        && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified && current.DataEmpty
                        && ((current.DestinationExists && current.PublishedFilesMatch && !current.StageExists)
                            || (current.StageExists && current.StagedFilesMatch && !current.DestinationExists))
                        && (current.DestinationExists || evidence.RootLeasePresent),
                        "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED");
                    Require(evidence.ReceiptSha256 == reviewedReceiptSha256 && evidence.JournalSha256 == reviewedJournalSha256,
                        "RESTORE_RETRY_PREPARATION_EVIDENCE_CHANGED");
                    var destination = Path.Combine(Path.GetFullPath(uploadsRoot), "tenants", target.CurrentTenantId.ToString("N"));
                    var stage = Path.Combine(inspected.Path, "files");
                    if (current.DestinationExists)
                    {
                        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        Require(string.Equals(Path.GetPathRoot(destination), Path.GetPathRoot(stage), comparison),
                            "RESTORE_SAME_VOLUME_REQUIRED");
                    }
                    progress?.Report(TenantRecoveryRetryPreparationPhase.EvidenceVerified);
                    ct.ThrowIfCancellationRequested();
                    // After the first move cancellation cannot rewind files. No overwrite, copy/delete
                    // fallback or new receipt; an interrupted operation stays blocked for review.
                    if (current.DestinationExists) { Directory.Move(destination, stage); moved = true; }
                    progress?.Report(TenantRecoveryRetryPreparationPhase.FilesQuarantined);
                    if (!moved) ct.ThrowIfCancellationRequested();
                    if (evidence.RootLeasePresent) { inspected.ArchiveLease(); moved = true; }
                    result = new(evidence.ArchiveId, evidence.JournalSha256, evidence.ReceiptSha256);
                    progress?.Report(TenantRecoveryRetryPreparationPhase.LeaseArchived);
                    return Task.CompletedTask;
                }, "RESTORE_RETRY_PENDING_PREPARATION_FAILED", ct, selection);
            return result!;
        }
        catch (OperationCanceledException) when (!moved) { throw; }
        catch (TenantRecoveryException) when (!moved) { throw; }
        catch { throw new TenantRecoveryException(moved ? "RESTORE_RETRY_PREPARATION_MOVED_REVIEW_REQUIRED" : "RESTORE_RETRY_PENDING_PREPARATION_FAILED"); }
    }
}
