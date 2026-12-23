using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using IVA.HotelManagement.Web.Platform;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace IVA.HotelManagement.Web.Services;

// Server-owned rehearsal allowlist. No path, credential, tenant or evidence selection comes from HTTP.
public sealed class TenantRecoveryOperatorOptions
{
    public bool Enabled { get; set; }
    public bool EnablePendingFinalizationCompletion { get; set; }
    public bool EnablePendingRetryArchiveCompletion { get; set; }
    public bool EnablePendingRetryArchivePreparation { get; set; }
    public string AuditRoot { get; set; } = "";
    public List<TenantRecoveryOperatorCase> Cases { get; set; } = [];
}

public sealed class TenantRecoveryOperatorCase
{
    public string Id { get; set; } = "";
    public Guid TenantId { get; set; }
    public string ConnectionString { get; set; } = "";
    public string PackagePath { get; set; } = "";
    public string UploadsRoot { get; set; } = "";
    public string WorkRoot { get; set; } = "";
    public string KeyRingPath { get; set; } = "";
    public string KeyRingApplicationName { get; set; } = "";
    public string? EvidenceId { get; set; }
    public bool AllowPendingFinalizationCompletion { get; set; }
    public bool AllowPendingRetryArchiveCompletion { get; set; }
    public bool AllowPendingRetryArchivePreparation { get; set; }
}

public sealed record TenantRecoveryOperatorResult(string? ErrorCode, TenantRecoveryInspectionReport? Current,
    TenantRecoveryEvidenceReport? Evidence)
{
    public string? CompletionToken { get; init; }
    public TenantRecoveryCompletionReport? Completion { get; init; }
    public string? RetryCompletionToken { get; init; }
    public TenantRecoveryRetryCompletionReport? RetryCompletion { get; init; }
    public string? RetryPreparationToken { get; init; }
    public TenantRecoveryRetryPreparationReport? RetryPreparation { get; init; }
    public bool WriteAttempted { get; init; }
    public string? AuditOperationId { get; init; }
    public TenantRecoveryAuditRecord? Audit { get; init; }
    public bool ReadOnly => !WriteAttempted && Completion == null && RetryCompletion == null && RetryPreparation == null;
    public bool AutomaticResumeAllowed => false;
    public bool ProductionAccepted => false;
}

/// <summary>Owner-only inspection with separately enabled, explicitly confirmed pending archive completion.</summary>
public sealed class TenantRecoveryOperator(IOptions<TenantRecoveryOperatorOptions> options, PlatformAuthorization authorization,
    IDataProtectionProvider? confirmations = null, ITenantRecoveryOperatorAudit? audit = null)
{
    public bool Enabled => options.Value.Enabled;
    public bool CompletionEnabled => Enabled && options.Value.EnablePendingFinalizationCompletion;
    public bool RetryCompletionEnabled => Enabled && options.Value.EnablePendingRetryArchiveCompletion;
    public bool RetryPreparationEnabled => Enabled && options.Value.EnablePendingRetryArchivePreparation;

    public string[] ListCases(ClaimsPrincipal principal)
    {
        Authorize(principal);
        var cases = options.Value.Cases;
        Require(cases is { Count: > 0 and <= 20 } && cases.All(c => c != null
            && Regex.IsMatch(c.Id ?? "", "\\A[a-z0-9][a-z0-9-]{0,63}\\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            && cases.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == cases.Count, "RECOVERY_OPERATOR_CONFIGURATION_INVALID");
        return cases.Select(c => c.Id).Order(StringComparer.Ordinal).ToArray();
    }

    public Task<TenantRecoveryOperatorResult> InspectAsync(ClaimsPrincipal principal, string? caseId,
        bool offlineCopyAcknowledged, CancellationToken ct = default) =>
        UseCaseAsync(principal, caseId, offlineCopyAcknowledged, async (selected, exporter, db, stream) =>
        {
            if (selected.EvidenceId != null)
            {
                var evidence = await exporter.InspectOfflineEvidenceAsync(db, stream, selected.UploadsRoot, selected.WorkRoot,
                    selected.EvidenceId, offlineCopyAcknowledged, ct);
                var result = new TenantRecoveryOperatorResult(null, evidence.Current, evidence);
                if (CompletionEnabled && selected.AllowPendingFinalizationCompletion
                    && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N")
                    && evidence.Kind == TenantRecoveryEvidenceKind.Finalization
                    && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified
                    && evidence.Current.State == TenantRestoreObservedState.CommittedDataAndFilesMatch)
                {
                    var owner = OwnerHash(principal);
                    var approval = new CompletionApproval(1, selected.Id, owner, evidence.ReceiptSha256,
                        evidence.JournalSha256, DateTimeOffset.UtcNow.AddMinutes(10));
                    result = result with { CompletionToken = ConfirmationProtector(selected.Id, owner).Protect(JsonSerializer.Serialize(approval)) };
                }
                if (RetryCompletionEnabled && selected.AllowPendingRetryArchiveCompletion
                    && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N")
                    && evidence.Kind == TenantRecoveryEvidenceKind.Retry && !evidence.CompletedArchive
                    && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified
                    && evidence.Current.DataEmpty && evidence.Current.StageExists && evidence.Current.StagedFilesMatch
                    && !evidence.Current.DestinationExists && !evidence.RootLeasePresent)
                {
                    var owner = OwnerHash(principal);
                    var approval = new RetryCompletionApproval(1, selected.Id, selected.TenantId, owner,
                        evidence.ReceiptSha256, evidence.JournalSha256, DateTimeOffset.UtcNow.AddMinutes(10));
                    result = result with { RetryCompletionToken = RetryConfirmationProtector(selected.Id, owner).Protect(JsonSerializer.Serialize(approval)) };
                }
                if (RetryPreparationEnabled && selected.AllowPendingRetryArchivePreparation
                    && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N")
                    && evidence.Kind == TenantRecoveryEvidenceKind.Retry && !evidence.CompletedArchive
                    && evidence.State == TenantRecoveryEvidenceState.PendingArchiveVerified && evidence.Current.DataEmpty
                    && ((evidence.Current.DestinationExists && evidence.Current.PublishedFilesMatch && !evidence.Current.StageExists)
                        || (evidence.Current.StageExists && evidence.Current.StagedFilesMatch && !evidence.Current.DestinationExists))
                    && (evidence.Current.DestinationExists || evidence.RootLeasePresent))
                {
                    var owner = OwnerHash(principal);
                    var approval = new RetryPreparationApproval(1, selected.Id, selected.TenantId, owner,
                        evidence.ReceiptSha256, evidence.JournalSha256, DateTimeOffset.UtcNow.AddMinutes(10));
                    result = result with { RetryPreparationToken = PreparationConfirmationProtector(selected.Id, owner).Protect(JsonSerializer.Serialize(approval)) };
                }
                return result;
            }
            return new(null, await exporter.InspectInterruptedOfflineCopyAsync(db, stream, selected.UploadsRoot,
                selected.WorkRoot, offlineCopyAcknowledged, ct), null);
        }, ct);

    public async Task<TenantRecoveryOperatorResult> CompletePendingFinalizationAsync(ClaimsPrincipal principal, string? caseId,
        string? approvalToken, bool offlineCopyAcknowledged, bool completionAcknowledged, CancellationToken ct = default)
    {
        TenantRecoveryAuditAttempt? attempt = null;
        var auditStarted = false;
        try
        {
            Authorize(principal);
            Require(CompletionEnabled, "RECOVERY_OPERATOR_COMPLETION_DISABLED");
            Require(offlineCopyAcknowledged, "OFFLINE_ACKNOWLEDGEMENT_REQUIRED");
            Require(completionAcknowledged, "RESTORE_COMPLETION_ACKNOWLEDGEMENT_REQUIRED");
            Require(ListCases(principal).Contains(caseId, StringComparer.Ordinal), "RECOVERY_OPERATOR_CASE_NOT_FOUND");
            var selected = options.Value.Cases.Single(c => c.Id == caseId);
            Require(selected.AllowPendingFinalizationCompletion
                && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N"), "RECOVERY_OPERATOR_COMPLETION_DISABLED");
            Require(approvalToken is { Length: > 0 and <= 4096 }, "RECOVERY_OPERATOR_APPROVAL_INVALID");
            var owner = OwnerHash(principal);
            CompletionApproval? approval;
            try { approval = JsonSerializer.Deserialize<CompletionApproval>(ConfirmationProtector(selected.Id, owner).Unprotect(approvalToken)); }
            catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_APPROVAL_INVALID"); }
            Require(approval != null && approval.Version == 1 && approval.CaseId == selected.Id && approval.OwnerHash == owner
                && approval.ExpiresAtUtc.Offset == TimeSpan.Zero && approval.ExpiresAtUtc > DateTimeOffset.UtcNow
                && approval.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(10), "RECOVERY_OPERATOR_APPROVAL_INVALID");
            Require(audit != null, "RECOVERY_OPERATOR_AUDIT_REQUIRED");
            ct.ThrowIfCancellationRequested();
            auditStarted = true;
            attempt = audit.Begin(selected, owner, approval.ReceiptSha256, approval.JournalSha256);
            var result = await UseCaseAsync(principal, caseId, offlineCopyAcknowledged, async (current, exporter, db, stream) =>
            {
                Require(CompletionEnabled && current.AllowPendingFinalizationCompletion
                    && current.EvidenceId == "restore-" + current.TenantId.ToString("N"), "RECOVERY_OPERATOR_COMPLETION_DISABLED");
                var completed = await exporter.CompletePendingFinalizationAsync(db, stream, current.UploadsRoot, current.WorkRoot,
                    approval.ReceiptSha256, approval.JournalSha256, offlineCopyAcknowledged, completionAcknowledged, ct);
                return new(null, completed.Current, null) { Completion = completed };
            }, ct, "RECOVERY_OPERATOR_COMPLETION_FAILED");
            // Even a failed write attempt may have moved evidence before losing its response.
            // Do not describe such a result as a read-only inspection.
            return FinishAudit(attempt, result with { WriteAttempted = true });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (attempt != null) FinishAudit(attempt, new("RECOVERY_OPERATOR_CANCELLED", null, null) { WriteAttempted = true });
            throw;
        }
        catch (TenantRecoveryException ex) { return attempt == null ? new(ex.Code, null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new(ex.Code, null, null) { WriteAttempted = true }); }
        catch { return attempt == null ? new("RECOVERY_OPERATOR_COMPLETION_FAILED", null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new("RECOVERY_OPERATOR_COMPLETION_FAILED", null, null) { WriteAttempted = true }); }
    }

    public async Task<TenantRecoveryOperatorResult> CompletePendingRetryArchiveAsync(ClaimsPrincipal principal, string? caseId,
        string? approvalToken, bool offlineCopyAcknowledged, bool completionAcknowledged, CancellationToken ct = default)
    {
        TenantRecoveryAuditAttempt? attempt = null;
        var auditStarted = false;
        try
        {
            Authorize(principal);
            Require(RetryCompletionEnabled, "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED");
            Require(offlineCopyAcknowledged, "OFFLINE_ACKNOWLEDGEMENT_REQUIRED");
            Require(completionAcknowledged, "RESTORE_RETRY_COMPLETION_ACKNOWLEDGEMENT_REQUIRED");
            Require(ListCases(principal).Contains(caseId, StringComparer.Ordinal), "RECOVERY_OPERATOR_CASE_NOT_FOUND");
            var selected = options.Value.Cases.Single(c => c.Id == caseId);
            Require(selected.AllowPendingRetryArchiveCompletion
                && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N"), "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED");
            Require(approvalToken is { Length: > 0 and <= 4096 }, "RECOVERY_OPERATOR_APPROVAL_INVALID");
            var owner = OwnerHash(principal);
            RetryCompletionApproval? approval;
            try { approval = JsonSerializer.Deserialize<RetryCompletionApproval>(RetryConfirmationProtector(selected.Id, owner).Unprotect(approvalToken)); }
            catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_APPROVAL_INVALID"); }
            Require(approval != null && approval.Version == 1 && approval.CaseId == selected.Id && approval.TenantId == selected.TenantId
                && approval.OwnerHash == owner && approval.ExpiresAtUtc.Offset == TimeSpan.Zero
                && approval.ExpiresAtUtc > DateTimeOffset.UtcNow && approval.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(10),
                "RECOVERY_OPERATOR_APPROVAL_INVALID");
            Require(audit != null, "RECOVERY_OPERATOR_AUDIT_REQUIRED");
            ct.ThrowIfCancellationRequested();
            auditStarted = true;
            attempt = audit.BeginRetryArchive(selected, owner, approval.ReceiptSha256, approval.JournalSha256);
            var result = await UseCaseAsync(principal, caseId, offlineCopyAcknowledged, async (current, exporter, db, stream) =>
            {
                Require(RetryCompletionEnabled && current.AllowPendingRetryArchiveCompletion && current.TenantId == approval.TenantId
                    && current.EvidenceId == "restore-" + current.TenantId.ToString("N"), "RECOVERY_OPERATOR_RETRY_COMPLETION_DISABLED");
                var completed = await exporter.CompletePendingRetryArchiveAsync(db, stream, current.UploadsRoot, current.WorkRoot,
                    approval.ReceiptSha256, approval.JournalSha256, offlineCopyAcknowledged, completionAcknowledged, ct: ct);
                return new(null, completed.Current, null) { RetryCompletion = completed };
            }, ct, "RECOVERY_OPERATOR_RETRY_COMPLETION_FAILED");
            return FinishAudit(attempt, result with { WriteAttempted = true });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (attempt != null) FinishAudit(attempt, new("RECOVERY_OPERATOR_CANCELLED", null, null) { WriteAttempted = true });
            throw;
        }
        catch (TenantRecoveryException ex) { return attempt == null ? new(ex.Code, null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new(ex.Code, null, null) { WriteAttempted = true }); }
        catch { return attempt == null ? new("RECOVERY_OPERATOR_RETRY_COMPLETION_FAILED", null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new("RECOVERY_OPERATOR_RETRY_COMPLETION_FAILED", null, null) { WriteAttempted = true }); }
    }

    public async Task<TenantRecoveryOperatorResult> PreparePendingRetryArchiveAsync(ClaimsPrincipal principal, string? caseId,
        string? approvalToken, bool offlineCopyAcknowledged, bool preparationAcknowledged, CancellationToken ct = default)
    {
        TenantRecoveryAuditAttempt? attempt = null;
        var auditStarted = false;
        try
        {
            Authorize(principal);
            Require(RetryPreparationEnabled, "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED");
            Require(offlineCopyAcknowledged, "OFFLINE_ACKNOWLEDGEMENT_REQUIRED");
            Require(preparationAcknowledged, "RESTORE_RETRY_PREPARATION_ACKNOWLEDGEMENT_REQUIRED");
            Require(ListCases(principal).Contains(caseId, StringComparer.Ordinal), "RECOVERY_OPERATOR_CASE_NOT_FOUND");
            var selected = options.Value.Cases.Single(c => c.Id == caseId);
            Require(selected.AllowPendingRetryArchivePreparation
                && selected.EvidenceId == "restore-" + selected.TenantId.ToString("N"), "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED");
            Require(approvalToken is { Length: > 0 and <= 4096 }, "RECOVERY_OPERATOR_APPROVAL_INVALID");
            var owner = OwnerHash(principal);
            RetryPreparationApproval? approval;
            try { approval = JsonSerializer.Deserialize<RetryPreparationApproval>(PreparationConfirmationProtector(selected.Id, owner).Unprotect(approvalToken)); }
            catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_APPROVAL_INVALID"); }
            Require(approval != null && approval.Version == 1 && approval.CaseId == selected.Id && approval.TenantId == selected.TenantId
                && approval.OwnerHash == owner && approval.ExpiresAtUtc.Offset == TimeSpan.Zero
                && approval.ExpiresAtUtc > DateTimeOffset.UtcNow && approval.ExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(10),
                "RECOVERY_OPERATOR_APPROVAL_INVALID");
            Require(audit != null, "RECOVERY_OPERATOR_AUDIT_REQUIRED");
            ct.ThrowIfCancellationRequested();
            auditStarted = true;
            attempt = audit.BeginRetryPreparation(selected, owner, approval.ReceiptSha256, approval.JournalSha256);
            var result = await UseCaseAsync(principal, caseId, offlineCopyAcknowledged, async (current, exporter, db, stream) =>
            {
                Require(RetryPreparationEnabled && current.AllowPendingRetryArchivePreparation && current.TenantId == approval.TenantId
                    && current.EvidenceId == "restore-" + current.TenantId.ToString("N"), "RECOVERY_OPERATOR_RETRY_PREPARATION_DISABLED");
                var prepared = await exporter.PreparePendingRetryArchiveAsync(db, stream, current.UploadsRoot, current.WorkRoot,
                    approval.ReceiptSha256, approval.JournalSha256, offlineCopyAcknowledged, preparationAcknowledged, ct: ct);
                // No stale pre-move inspection report or completion approval is returned after mutation.
                return new(null, null, null) { RetryPreparation = prepared };
            }, ct, "RECOVERY_OPERATOR_RETRY_PREPARATION_FAILED");
            return FinishAudit(attempt, result with { WriteAttempted = true }, preparation: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (attempt != null) FinishAudit(attempt, new("RECOVERY_OPERATOR_CANCELLED", null, null) { WriteAttempted = true }, preparation: true);
            throw;
        }
        catch (TenantRecoveryException ex) { return attempt == null ? new(ex.Code, null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new(ex.Code, null, null) { WriteAttempted = true }, preparation: true); }
        catch { return attempt == null ? new("RECOVERY_OPERATOR_RETRY_PREPARATION_FAILED", null, null) { WriteAttempted = auditStarted } : FinishAudit(attempt, new("RECOVERY_OPERATOR_RETRY_PREPARATION_FAILED", null, null) { WriteAttempted = true }, preparation: true); }
    }

    public TenantRecoveryOperatorResult ReadAudit(ClaimsPrincipal principal, string operationId)
    {
        try
        {
            Authorize(principal);
            Require(audit != null, "RECOVERY_OPERATOR_AUDIT_REQUIRED");
            return new(null, null, null) { AuditOperationId = operationId, Audit = audit.Read(operationId) };
        }
        catch (TenantRecoveryException ex) { return new(ex.Code, null, null); }
        catch { return new("RECOVERY_OPERATOR_AUDIT_INVALID", null, null); }
    }

    private TenantRecoveryOperatorResult FinishAudit(TenantRecoveryAuditAttempt attempt, TenantRecoveryOperatorResult result, bool preparation = false)
    {
        try { return result with { AuditOperationId = attempt.OperationId, Audit = preparation
            ? audit!.FinishRetryPreparation(attempt, result.ErrorCode, result.RetryPreparation?.ArchiveId)
            : audit!.Finish(attempt, result.ErrorCode, result.Completion?.ArchiveId ?? result.RetryCompletion?.ArchiveId) }; }
        catch { return result with { ErrorCode = "RECOVERY_OPERATOR_AUDIT_RESULT_REQUIRED", AuditOperationId = attempt.OperationId }; }
    }

    private async Task<TenantRecoveryOperatorResult> UseCaseAsync(ClaimsPrincipal principal, string? caseId,
        bool offlineCopyAcknowledged,
        Func<TenantRecoveryOperatorCase, TenantRecoveryExport, ApplicationDbContext, Stream, Task<TenantRecoveryOperatorResult>> action,
        CancellationToken ct, string failureCode = "RECOVERY_OPERATOR_INSPECTION_FAILED")
    {
        try
        {
            Authorize(principal);
            Require(offlineCopyAcknowledged, "OFFLINE_ACKNOWLEDGEMENT_REQUIRED");
            var ids = ListCases(principal);
            Require(ids.Contains(caseId, StringComparer.Ordinal), "RECOVERY_OPERATOR_CASE_NOT_FOUND");
            var selected = options.Value.Cases.Single(c => c.Id == caseId);
            // Reject normal/demo/remote DBs before even opening a configured file or keyring.
            var connection = new NpgsqlConnectionStringBuilder(selected.ConnectionString);
            Require(connection.Host is "localhost" or "127.0.0.1" && selected.TenantId != Guid.Empty
                && Regex.IsMatch(connection.Database ?? "", "\\AIVA_TenantRecovery_[0-9a-f]{32}\\z"), "RECOVERY_OPERATOR_TARGET_REJECTED");
            connection.Timeout = 5; connection.CommandTimeout = 30; connection.Pooling = false;
            connection.IncludeErrorDetail = false;
            Require(!string.IsNullOrWhiteSpace(selected.KeyRingApplicationName) && selected.KeyRingApplicationName.Length <= 128,
                "RECOVERY_OPERATOR_CONFIGURATION_INVALID");
            var paths = new[] { selected.PackagePath, selected.UploadsRoot, selected.WorkRoot, selected.KeyRingPath };
            Require(paths.All(Path.IsPathFullyQualified), "RECOVERY_OPERATOR_CONFIGURATION_INVALID");
            foreach (var path in paths) CheckPath(path);
            var uploads = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected.UploadsRoot));
            Require(new[] { selected.PackagePath, selected.WorkRoot, selected.KeyRingPath }.All(p => !Inside(p, uploads))
                && !Inside(uploads, selected.WorkRoot), "RECOVERY_OPERATOR_STORAGE_NOT_PRIVATE");
            Require(Directory.Exists(selected.UploadsRoot) && Directory.Exists(selected.WorkRoot) && Directory.Exists(selected.KeyRingPath),
                "RECOVERY_OPERATOR_STORAGE_REQUIRED");
            var keys = Directory.EnumerateFiles(selected.KeyRingPath, "*.xml").Take(65).ToArray();
            Require(keys.Length is > 0 and <= 64 && keys.Any(p => Path.GetFileName(p).StartsWith("key-", StringComparison.Ordinal)),
                "RECOVERY_OPERATOR_KEYRING_REQUIRED");
            foreach (var key in keys)
            {
                CheckPath(key);
                Require(new FileInfo(key).Length is > 0 and <= 262144, "RECOVERY_OPERATOR_KEYRING_REQUIRED");
            }
            await using var stream = new FileStream(selected.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Require(stream.Length is > 0 and <= TenantRecoveryExport.MaxPackageBytes, "PACKAGE_SIZE_INVALID");
            // Reading cannot create a replacement key, directory or keyring when keys are missing.
            var provider = DataProtectionProvider.Create(new DirectoryInfo(selected.KeyRingPath),
                b => b.SetApplicationName(selected.KeyRingApplicationName).DisableAutomaticKeyGeneration());
            await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(connection.ConnectionString).Options, new OperatorTenant(selected.TenantId));
            var exporter = new TenantRecoveryExport(provider);
            return await action(selected, exporter, db, stream);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TenantRecoveryException ex) { return new(ex.Code, null, null); }
        catch { return new(failureCode, null, null); }
    }

    private static string OwnerHash(ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        Require(id is { Length: > 0 and <= 256 }, "RECOVERY_OPERATOR_OWNER_ID_REQUIRED");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }

    private IDataProtector ConfirmationProtector(string caseId, string owner)
    {
        Require(confirmations != null, "RECOVERY_OPERATOR_APPROVAL_UNAVAILABLE");
        return confirmations.CreateProtector("IVA.TenantRecovery.PendingFinalizationApproval.v1", caseId, owner);
    }

    private sealed record CompletionApproval(int Version, string CaseId, string OwnerHash, string ReceiptSha256,
        string JournalSha256, DateTimeOffset ExpiresAtUtc);

    private IDataProtector RetryConfirmationProtector(string caseId, string owner)
    {
        Require(confirmations != null, "RECOVERY_OPERATOR_APPROVAL_UNAVAILABLE");
        return confirmations.CreateProtector("IVA.TenantRecovery.PendingRetryArchiveApproval.v1", caseId, owner);
    }

    private sealed record RetryCompletionApproval(int Version, string CaseId, Guid TenantId, string OwnerHash,
        string ReceiptSha256, string JournalSha256, DateTimeOffset ExpiresAtUtc);

    private IDataProtector PreparationConfirmationProtector(string caseId, string owner)
    {
        Require(confirmations != null, "RECOVERY_OPERATOR_APPROVAL_UNAVAILABLE");
        return confirmations.CreateProtector("IVA.TenantRecovery.PendingRetryPreparationApproval.v1", caseId, owner);
    }

    private sealed record RetryPreparationApproval(int Version, string CaseId, Guid TenantId, string OwnerHash,
        string ReceiptSha256, string JournalSha256, DateTimeOffset ExpiresAtUtc);

    private void Authorize(ClaimsPrincipal principal)
    {
        Require(authorization.IsOwner(principal), "RECOVERY_OPERATOR_FORBIDDEN");
        Require(Enabled, "RECOVERY_OPERATOR_DISABLED");
    }

    private static bool Inside(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return resolved.Equals(boundary, comparison) || resolved.StartsWith(boundary + Path.DirectorySeparatorChar, comparison);
    }

    private static void CheckPath(string path)
    {
        var resolved = Path.GetFullPath(path);
        if (File.Exists(resolved)) Require(!File.GetAttributes(resolved).HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
        for (var directory = new DirectoryInfo(Directory.Exists(resolved) ? resolved : Path.GetDirectoryName(resolved)!);
             directory != null; directory = directory.Parent)
            if (directory.Exists) Require(!directory.Attributes.HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string code)
    {
        if (!condition) throw new TenantRecoveryException(code);
    }

    private sealed record OperatorTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "offline-rehearsal", "Offline rehearsal");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
