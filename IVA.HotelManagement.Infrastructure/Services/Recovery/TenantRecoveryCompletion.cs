using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRecoveryCompletionPhase { EvidenceVerified, EvidenceArchived }

public sealed record TenantRecoveryCompletionReport(string ArchiveId, string JournalSha256, string ReceiptSha256,
    TenantRecoveryInspectionReport Current)
{
    public bool PendingFinalizationCompleted => true;
    public bool OriginalEvidencePreserved => true;
    public bool TenantActivated => false;
    public bool RestoreStarted => false;
    public bool ProductionAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Explicit completion of only the rename in an authenticated pending finalization.
    /// Revalidates current SQL/files and exact reviewed receipt/journal under the existing locks.
    /// Preserves the original decision, journal and lease; never resolves retries or conflicting data.
    /// All normal writers must stay stopped. Caller must separately authorize the operator.
    /// </summary>
    public Task<TenantRecoveryCompletionReport> CompletePendingFinalizationAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, string reviewedReceiptSha256,
        string reviewedJournalSha256, bool offlineCopyAcknowledged, bool completionAcknowledged, CancellationToken ct = default)
        => CompletePendingFinalizationAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
            reviewedReceiptSha256, reviewedJournalSha256, offlineCopyAcknowledged, completionAcknowledged, null, ct);

    public async Task<TenantRecoveryCompletionReport> CompletePendingFinalizationAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, string reviewedReceiptSha256,
        string reviewedJournalSha256, bool offlineCopyAcknowledged, bool completionAcknowledged,
        IProgress<TenantRecoveryCompletionPhase>? progress, CancellationToken ct = default)
    {
        var archived = false;
        try
        {
            Require(completionAcknowledged, "RESTORE_COMPLETION_ACKNOWLEDGEMENT_REQUIRED");
            Require(IsReviewedHash(reviewedReceiptSha256) && IsReviewedHash(reviewedJournalSha256), "RESTORE_COMPLETION_REVIEW_REQUIRED");
            var selection = new EvidenceSelection("restore-" + target.CurrentTenantId.ToString("N")) { CompletePendingFinalization = true };
            TenantRecoveryCompletionReport? result = null;
            await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
                offlineCopyAcknowledged, (current, inspected) =>
                {
                    var evidence = DescribeEvidence(current, selection.Metadata!);
                    Require(evidence.Kind == TenantRecoveryEvidenceKind.Finalization && !evidence.CompletedArchive
                        && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified
                        && current.State == TenantRestoreObservedState.CommittedDataAndFilesMatch,
                        "RESTORE_COMPLETION_MATCH_REQUIRED");
                    Require(evidence.ReceiptSha256 == reviewedReceiptSha256 && evidence.JournalSha256 == reviewedJournalSha256,
                        "RESTORE_COMPLETION_EVIDENCE_CHANGED");
                    var destination = Path.Combine(Path.GetDirectoryName(inspected.Path)!, evidence.ArchiveId);
                    CheckAncestors(destination);
                    Require(!File.Exists(destination) && !Directory.Exists(destination), "RESTORE_EVIDENCE_CONFLICT");
                    progress?.Report(TenantRecoveryCompletionPhase.EvidenceVerified);
                    ct.ThrowIfCancellationRequested();
                    // The only mutation: same-parent rename of the original authenticated evidence.
                    // No new decision, overwrite, deletion, SQL write or copy/delete fallback.
                    Directory.Move(inspected.Path, destination);
                    archived = true;
                    result = new(evidence.ArchiveId, evidence.JournalSha256, evidence.ReceiptSha256, current);
                    progress?.Report(TenantRecoveryCompletionPhase.EvidenceArchived);
                    return Task.CompletedTask;
                }, "RESTORE_COMPLETION_FAILED", ct, selection);
            return result!;
        }
        catch (OperationCanceledException) when (!archived) { throw; }
        catch (TenantRecoveryException) when (!archived) { throw; }
        catch { throw new TenantRecoveryException(archived ? "RESTORE_COMPLETION_ARCHIVED_REVIEW_REQUIRED" : "RESTORE_COMPLETION_FAILED"); }
    }

    private static bool IsReviewedHash(string value) => value != null
        && Regex.IsMatch(value, "\\A[0-9a-f]{64}\\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
