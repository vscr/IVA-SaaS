using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRecoveryEvidenceKind { Retry, Finalization }
public enum TenantRecoveryEvidenceState { ManualReviewRequired, PendingArchiveVerified, CompletedArchiveVerified }

public sealed record TenantRecoveryEvidenceReport(TenantRecoveryEvidenceKind Kind, TenantRecoveryEvidenceState State,
    string ArchiveId, string JournalSha256, string ReceiptSha256, string RecordedDecision, DateTimeOffset RecordedAtUtc,
    bool CompletedArchive, bool RootLeasePresent, bool ArchivedLeasePresent, bool OtherOperationPresent,
    bool EvidenceFilesMatch, TenantRecoveryInspectionReport Current)
{
    public bool ReceiptAuthenticated => true;
    public bool ReadOnly => true;
    public bool RequiresOperatorReview => true;
    public bool AutomaticResumeAllowed => false;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Read-only verification of a partial resolution or completed archive in an offline rehearsal.
    /// evidenceId is a single generated restore-/retry-/resolved- directory name, never a path.
    /// Authenticates historical decisions separately from current SQL/files; never resumes them.
    /// All writers must remain stopped. This API is not an operator authorization boundary.
    /// </summary>
    public async Task<TenantRecoveryEvidenceReport> InspectOfflineEvidenceAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, string evidenceId,
        bool offlineCopyAcknowledged, CancellationToken ct = default)
    {
        var selection = new EvidenceSelection(evidenceId);
        var current = await InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage, uploadsRoot, privateWorkRoot,
            offlineCopyAcknowledged, null, "RESTORE_EVIDENCE_INSPECTION_FAILED", ct, selection);
        return DescribeEvidence(current, selection.Metadata!);
    }

    private static TenantRecoveryEvidenceReport DescribeEvidence(TenantRecoveryInspectionReport current, EvidenceMetadata metadata)
    {
        var filesMatch = metadata.Kind == TenantRecoveryEvidenceKind.Finalization
            ? current.PublishedFilesMatch && !current.StageExists
            : current.StagedFilesMatch || (!metadata.CompletedArchive && !current.StageExists
                && current.PublishedFilesMatch && metadata.Decision == nameof(TenantRestoreObservedState.EmptyDataWithPublishedFiles));
        var consistent = metadata.Kind == TenantRecoveryEvidenceKind.Finalization
            ? current.DataMatchesPackage && filesMatch
            : metadata.CompletedArchive
                ? current.StagedFilesMatch && ((current.DataEmpty && !current.DestinationExists)
                    || (current.DataMatchesPackage && current.PublishedFilesMatch))
                : current.DataEmpty && filesMatch && !(current.StageExists && current.DestinationExists);
        // A historical empty-result receipt never proves that today's business data is empty.
        // A later successful normal restore may match the package while archive files remain intact.
        var conflictingLeases = metadata.Kind == TenantRecoveryEvidenceKind.Retry && metadata.RootLeasePresent && metadata.ArchivedLeasePresent;
        var state = consistent && !metadata.OtherOperationPresent && !conflictingLeases
            ? metadata.CompletedArchive ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified
            : TenantRecoveryEvidenceState.ManualReviewRequired;
        return new(metadata.Kind, state, metadata.ArchiveId, metadata.JournalSha256, metadata.ReceiptSha256,
            metadata.Decision, metadata.RecordedAtUtc, metadata.CompletedArchive, metadata.RootLeasePresent,
            metadata.ArchivedLeasePresent, metadata.OtherOperationPresent, filesMatch, current);
    }

    private sealed class EvidenceSelection(string id)
    {
        public string Id { get; } = id;
        public bool CompletePendingFinalization { get; init; }
        public bool CompletePendingRetryArchive { get; init; }
        public bool PreparePendingRetryArchive { get; init; }
        public EvidenceMetadata? Metadata { get; set; }
    }

    private sealed record EvidenceMetadata(TenantRecoveryEvidenceKind Kind, string ArchiveId, string JournalSha256,
        string ReceiptSha256, string Decision, DateTimeOffset RecordedAtUtc, bool CompletedArchive,
        bool RootLeasePresent, bool ArchivedLeasePresent, bool OtherOperationPresent);

    private static void ValidateEvidenceId(string id, Guid tenant)
    {
        Require(id != null && id.Length <= 110 && (id == "restore-" + tenant.ToString("N")
            || Regex.IsMatch(id, "\\A(?:retry|resolved)-" + tenant.ToString("N") + "-[0-9a-f]{32}\\z",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))), "RESTORE_EVIDENCE_ID_INVALID");
    }

    private async Task<EvidenceMetadata> ReadEvidence(string operation, string evidenceId, string operationId,
        RestoreJournal journal, byte[] journalBytes, bool rootLeasePresent, string work, CancellationToken ct)
    {
        var entries = Directory.EnumerateFileSystemEntries(operation).Take(6).ToArray();
        Require(entries.Length <= 4 && entries.All(p => Path.GetFileName(p) is "journal.json" or "retry.json"
            or "finalization.json" or "files" or "previous-lease"), "RESTORE_EVIDENCE_INCOMPLETE");
        foreach (var entry in entries)
            Require(!File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
        var retry = entries.Any(p => Path.GetFileName(p) == "retry.json");
        var finalization = entries.Any(p => Path.GetFileName(p) == "finalization.json");
        Require(retry != finalization, "RESTORE_EVIDENCE_INCOMPLETE");
        var kind = retry ? TenantRecoveryEvidenceKind.Retry : TenantRecoveryEvidenceKind.Finalization;
        var bytes = await ReadRecoveryMetadata(Path.Combine(operation, retry ? "retry.json" : "finalization.json"),
            "RESTORE_RECEIPT_INVALID", ct);
        using var envelope = JsonDocument.Parse(bytes);
        Require(envelope.RootElement.GetProperty("Version").GetInt32() == 1, "RESTORE_RECEIPT_VERSION_UNSUPPORTED");
        RestoreJournal receiptJournal;
        string archiveId, journalHash, decision;
        DateTimeOffset recordedAt;
        try
        {
            var purpose = retry ? "IVA.TenantRecovery.OfflineRetry.v1" : "IVA.TenantRecovery.OfflineFinalization.v1";
            var plain = protection.CreateProtector(purpose, journal.TenantId.ToString("N"))
                .Unprotect(envelope.RootElement.GetProperty("Protected").GetBytesFromBase64());
            if (retry)
            {
                var receipt = JsonSerializer.Deserialize<RetryReceipt>(plain);
                Require(receipt != null && receipt.Version == 1, "RESTORE_RECEIPT_INVALID");
                receiptJournal = receipt.Journal; archiveId = receipt.ArchiveId; journalHash = receipt.JournalSha256;
                decision = receipt.ObservedState; recordedAt = receipt.PreparedAtUtc;
                Require((decision == nameof(TenantRestoreObservedState.EmptyDataWithPublishedFiles) && journal.Phase != "committed")
                    || (decision == nameof(TenantRestoreObservedState.EmptyDataWithStagedFiles) && journal.Phase is "staging" or "publishing"),
                    "RESTORE_RECEIPT_INVALID");
            }
            else
            {
                var receipt = JsonSerializer.Deserialize<FinalizationReceipt>(plain);
                Require(receipt != null && receipt.Version == 1, "RESTORE_RECEIPT_INVALID");
                receiptJournal = receipt.Journal; archiveId = receipt.ArchiveId; journalHash = receipt.JournalSha256;
                decision = receipt.Decision; recordedAt = receipt.FinalizedAtUtc;
                Require(decision == nameof(TenantRestoreObservedState.CommittedDataAndFilesMatch)
                    && journal.Phase is "commit-intent" or "committed", "RESTORE_RECEIPT_INVALID");
            }
        }
        catch (TenantRecoveryException) { throw; }
        catch { throw new TenantRecoveryException("RESTORE_RECEIPT_INVALID"); }
        ValidateEvidenceId(archiveId, journal.TenantId);
        Require(archiveId.StartsWith(retry ? "retry-" : "resolved-", StringComparison.Ordinal)
            && receiptJournal == journal && journalHash == Hash(journalBytes)
            && recordedAt != default && recordedAt.Offset == TimeSpan.Zero, "RESTORE_RECEIPT_MISMATCH");
        var complete = evidenceId != operationId;
        Require(!complete || evidenceId == archiveId, "RESTORE_RECEIPT_MISMATCH");
        // A pending receipt must not have another copy at its planned destination.
        var archivePath = Path.Combine(work, archiveId);
        if (!complete)
        {
            CheckAncestors(archivePath);
            Require(!File.Exists(archivePath) && !Directory.Exists(archivePath), "RESTORE_EVIDENCE_CONFLICT");
        }
        var previousLease = Path.Combine(operation, "previous-lease");
        Require(!Directory.Exists(previousLease), "RESTORE_LEASE_INVALID");
        var archivedLeasePresent = File.Exists(previousLease);
        if (archivedLeasePresent)
        {
            // The marker contents are neither logged nor interpreted as a completion decision.
            using var lease = new FileStream(previousLease, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        if (!retry)
            Require(!archivedLeasePresent && !Directory.Exists(Path.Combine(operation, "files")), "RESTORE_EVIDENCE_INCOMPLETE");
        var otherOperation = complete && (Directory.Exists(Path.Combine(work, operationId)) || File.Exists(Path.Combine(work, operationId)));
        return new(kind, archiveId, journalHash, Hash(bytes), decision, recordedAt, complete,
            rootLeasePresent, archivedLeasePresent, otherOperation);
    }
}
