using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public sealed record TenantRecoveryRetryCompletionReport(string ArchiveId, string JournalSha256, string ReceiptSha256,
    TenantRecoveryInspectionReport Current)
{
    public bool PendingRetryArchiveCompleted => true;
    public bool OriginalEvidencePreserved => true;
    public bool NormalRestoreChecksRequired => true;
    public bool RestoreStarted => false;
    public bool TenantActivated => false;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Completes only the final rename of an authenticated offline retry preparation.
    /// Requires empty business data, exact quarantined files, no published directory and no root lease.
    /// Preserves the original decision/journal/files/archived lease. Never moves uploads or a lease,
    /// starts a restore, or resolves conflicting data. All writers must remain stopped.
    /// Caller must separately authorize the operator; this core API is not an authorization boundary.
    /// </summary>
    public async Task<TenantRecoveryRetryCompletionReport> CompletePendingRetryArchiveAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, string reviewedReceiptSha256,
        string reviewedJournalSha256, bool offlineCopyAcknowledged, bool completionAcknowledged,
        IProgress<TenantRecoveryCompletionPhase>? progress = null, CancellationToken ct = default)
    {
        var archived = false;
        try
        {
            Require(completionAcknowledged, "RESTORE_RETRY_COMPLETION_ACKNOWLEDGEMENT_REQUIRED");
            Require(IsReviewedHash(reviewedReceiptSha256) && IsReviewedHash(reviewedJournalSha256),
                "RESTORE_RETRY_COMPLETION_REVIEW_REQUIRED");
            var selection = new EvidenceSelection("restore-" + target.CurrentTenantId.ToString("N")) { CompletePendingRetryArchive = true };
            TenantRecoveryRetryCompletionReport? result = null;
            await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
                offlineCopyAcknowledged, (current, inspected) =>
                {
                    var evidence = DescribeEvidence(current, selection.Metadata!);
                    // The original journal may say commit-intent even though preparation has already
                    // quarantined its published files. Judge the authenticated retry and current bytes,
                    // never reinterpret that unchanged journal as proof of a committed restore.
                    Require(evidence.Kind == TenantRecoveryEvidenceKind.Retry && !evidence.CompletedArchive
                        && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified
                        && current.DataEmpty && current.StageExists && current.StagedFilesMatch
                        && !current.DestinationExists && !evidence.RootLeasePresent,
                        "RESTORE_RETRY_COMPLETION_MATCH_REQUIRED");
                    Require(evidence.ReceiptSha256 == reviewedReceiptSha256 && evidence.JournalSha256 == reviewedJournalSha256,
                        "RESTORE_RETRY_COMPLETION_EVIDENCE_CHANGED");
                    var destination = Path.Combine(Path.GetDirectoryName(inspected.Path)!, evidence.ArchiveId);
                    CheckAncestors(destination);
                    Require(!File.Exists(destination) && !Directory.Exists(destination), "RESTORE_EVIDENCE_CONFLICT");
                    progress?.Report(TenantRecoveryCompletionPhase.EvidenceVerified);
                    ct.ThrowIfCancellationRequested();
                    // Only mutation: same-parent rename. No new receipt, lease move, SQL write,
                    // overwrite, deletion or copy/delete fallback; normal restore remains separate.
                    Directory.Move(inspected.Path, destination);
                    archived = true;
                    result = new(evidence.ArchiveId, evidence.JournalSha256, evidence.ReceiptSha256, current);
                    progress?.Report(TenantRecoveryCompletionPhase.EvidenceArchived);
                    return Task.CompletedTask;
                }, "RESTORE_RETRY_COMPLETION_FAILED", ct, selection);
            return result!;
        }
        catch (OperationCanceledException) when (!archived) { throw; }
        catch (TenantRecoveryException) when (!archived) { throw; }
        catch { throw new TenantRecoveryException(archived ? "RESTORE_RETRY_COMPLETION_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_RETRY_COMPLETION_FAILED"); }
    }
}
