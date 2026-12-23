using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Services;

public sealed record TenantRecoveryAuditRecord(string OperationId, string OwnerSha256, string CaseId, Guid TenantId,
    string ReceiptSha256, string JournalSha256, DateTimeOffset RequestedAtUtc, DateTimeOffset? FinishedAtUtc,
    string Status, string? ErrorCode, string? ArchiveId)
{
    public string Operation { get; init; } = "CompletePendingFinalization";
    public string? PreparedArchiveId { get; init; }
    public bool ReadOnly => true;
    public bool ProductionAccepted => false;
}

public sealed record TenantRecoveryAuditAttempt(string OperationId, string IntentSha256)
{
    internal string Root { get; init; } = "";
}

public interface ITenantRecoveryOperatorAudit
{
    TenantRecoveryAuditAttempt Begin(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256);
    TenantRecoveryAuditAttempt BeginRetryArchive(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256)
        => throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_REQUIRED");
    TenantRecoveryAuditAttempt BeginRetryPreparation(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256)
        => throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_REQUIRED");
    TenantRecoveryAuditRecord FinishRetryPreparation(TenantRecoveryAuditAttempt attempt, string? errorCode, string? preparedArchiveId)
        => throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_REQUIRED");
    TenantRecoveryAuditRecord Finish(TenantRecoveryAuditAttempt attempt, string? errorCode, string? archiveId);
    TenantRecoveryAuditRecord Read(string operationId);
}

/// <summary>Separate platform evidence. CreateNew + flush, authenticated records; no overwrite/delete API.</summary>
public sealed class TenantRecoveryOperatorAudit(IOptions<TenantRecoveryOperatorOptions> options, IDataProtectionProvider protection,
    IWebHostEnvironment environment, PersistentStoragePaths storage) : ITenantRecoveryOperatorAudit
{
    private const int MaxBytes = 16384;

    public TenantRecoveryAuditAttempt Begin(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256)
        => Begin(selected, ownerSha256, receiptSha256, journalSha256, "CompletePendingFinalization");

    public TenantRecoveryAuditAttempt BeginRetryArchive(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256)
        => Begin(selected, ownerSha256, receiptSha256, journalSha256, "CompletePendingRetryArchive");

    public TenantRecoveryAuditAttempt BeginRetryPreparation(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256)
        => Begin(selected, ownerSha256, receiptSha256, journalSha256, "PreparePendingRetryArchive");

    private TenantRecoveryAuditAttempt Begin(TenantRecoveryOperatorCase selected, string ownerSha256, string receiptSha256, string journalSha256, string operation)
    {
        try
        {
            Require(HashValue(ownerSha256) && HashValue(receiptSha256) && HashValue(journalSha256)
                && selected.TenantId != Guid.Empty && CaseValue(selected.Id), "RECOVERY_OPERATOR_AUDIT_INVALID");
            var root = Root();
            var id = Guid.NewGuid().ToString("N");
            var intent = new Intent(1, id, ownerSha256, selected.Id, selected.TenantId, receiptSha256, journalSha256,
                DateTimeOffset.UtcNow, operation, true, operation != "PreparePendingRetryArchive")
                { PreparationAcknowledged = operation == "PreparePendingRetryArchive" };
            var bytes = Protect(id, "intent", intent);
            Write(Path.Combine(root, id + ".intent.json"), bytes);
            return new(id, Hash(bytes)) { Root = root };
        }
        catch (TenantRecoveryException) { throw; }
        catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_UNAVAILABLE"); }
    }

    public TenantRecoveryAuditRecord Finish(TenantRecoveryAuditAttempt attempt, string? errorCode, string? archiveId)
        => FinishCore(attempt, errorCode, archiveId, preparation: false);

    public TenantRecoveryAuditRecord FinishRetryPreparation(TenantRecoveryAuditAttempt attempt, string? errorCode, string? preparedArchiveId)
        => FinishCore(attempt, errorCode, preparedArchiveId, preparation: true);

    private TenantRecoveryAuditRecord FinishCore(TenantRecoveryAuditAttempt attempt, string? errorCode, string? archiveId, bool preparation)
    {
        try
        {
            Require(Root() == attempt.Root, "RECOVERY_OPERATOR_AUDIT_UNAVAILABLE");
            var (intent, bytes) = LoadIntent(attempt.Root, attempt.OperationId);
            Require((intent.Operation == "PreparePendingRetryArchive") == preparation, "RECOVERY_OPERATOR_AUDIT_INVALID");
            Require(Hash(bytes) == attempt.IntentSha256 && (errorCode == null || CodeValue(errorCode)), "RECOVERY_OPERATOR_AUDIT_INVALID");
            Require(errorCode != null || ArchiveValue(archiveId, intent.TenantId, intent.Operation), "RECOVERY_OPERATOR_AUDIT_INVALID");
            Require(archiveId == null || ArchiveValue(archiveId, intent.TenantId, intent.Operation), "RECOVERY_OPERATOR_AUDIT_INVALID");
            var outcome = new Outcome(1, attempt.OperationId, attempt.IntentSha256, DateTimeOffset.UtcNow,
                errorCode == null ? preparation ? "Prepared" : "Completed" : "ReviewRequired", errorCode, preparation ? null : archiveId)
                { PreparedArchiveId = preparation ? archiveId : null };
            Write(Path.Combine(attempt.Root, attempt.OperationId + ".outcome.json"), Protect(attempt.OperationId, "outcome", outcome));
            return Read(attempt.OperationId);
        }
        catch (TenantRecoveryException) { throw; }
        catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_UNAVAILABLE"); }
    }

    public TenantRecoveryAuditRecord Read(string operationId)
    {
        try
        {
            Require(Match(operationId, "[0-9a-f]{32}"), "RECOVERY_OPERATOR_AUDIT_ID_INVALID");
            var root = Root();
            var (intent, bytes) = LoadIntent(root, operationId);
            var path = Path.Combine(root, operationId + ".outcome.json");
            Outcome? outcome = null;
            if (File.Exists(path) || Directory.Exists(path))
            {
                outcome = Unprotect<Outcome>(operationId, "outcome", ReadBytes(path));
                Require(outcome.Version == 1 && outcome.OperationId == operationId && outcome.IntentSha256 == Hash(bytes)
                    && outcome.FinishedAtUtc.Offset == TimeSpan.Zero && outcome.FinishedAtUtc >= intent.RequestedAtUtc
                    && ValidOutcome(intent, outcome), "RECOVERY_OPERATOR_AUDIT_INVALID");
            }
            return new(operationId, intent.OwnerSha256, intent.CaseId, intent.TenantId, intent.ReceiptSha256, intent.JournalSha256,
                intent.RequestedAtUtc, outcome?.FinishedAtUtc, outcome?.Status ?? "PendingReview", outcome?.ErrorCode, outcome?.ArchiveId)
                { Operation = intent.Operation, PreparedArchiveId = outcome?.PreparedArchiveId };
        }
        catch (TenantRecoveryException) { throw; }
        catch { throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_INVALID"); }
    }

    private (Intent, byte[]) LoadIntent(string root, string id)
    {
        Require(Match(id, "[0-9a-f]{32}"), "RECOVERY_OPERATOR_AUDIT_ID_INVALID");
        var bytes = ReadBytes(Path.Combine(root, id + ".intent.json"));
        var intent = Unprotect<Intent>(id, "intent", bytes);
        Require(intent.Version == 1 && intent.OperationId == id && HashValue(intent.OwnerSha256) && CaseValue(intent.CaseId)
            && intent.TenantId != Guid.Empty && HashValue(intent.ReceiptSha256) && HashValue(intent.JournalSha256)
            && intent.RequestedAtUtc.Offset == TimeSpan.Zero && intent.OfflineAcknowledged
            && (intent.Operation == "PreparePendingRetryArchive"
                ? intent.PreparationAcknowledged && !intent.CompletionAcknowledged
                : (intent.Operation is "CompletePendingFinalization" or "CompletePendingRetryArchive")
                    && intent.CompletionAcknowledged && !intent.PreparationAcknowledged), "RECOVERY_OPERATOR_AUDIT_INVALID");
        return (intent, bytes);
    }

    private string Root()
    {
        var configured = options.Value.AuditRoot;
        Require(!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured), "RECOVERY_OPERATOR_AUDIT_REQUIRED");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        Require(Directory.Exists(root), "RECOVERY_OPERATOR_AUDIT_UNAVAILABLE");
        var forbidden = new[] { environment.ContentRootPath, environment.WebRootPath, storage.UploadsPath, storage.DataProtectionKeysPath }
            .Concat(options.Value.Cases.SelectMany(c => new[] { c.PackagePath, c.UploadsRoot, c.WorkRoot, c.KeyRingPath }));
        Require(forbidden.Where(p => !string.IsNullOrWhiteSpace(p)).All(p => Path.IsPathFullyQualified(p) && !Overlaps(root, p)),
            "RECOVERY_OPERATOR_AUDIT_STORAGE_NOT_PRIVATE");
        foreach (var path in forbidden.Where(p => !string.IsNullOrWhiteSpace(p))) CheckPath(path);
        CheckPath(root);
        return root;
    }

    private static bool Overlaps(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)); b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return a.Equals(b, comparison) || a.StartsWith(b + Path.DirectorySeparatorChar, comparison) || b.StartsWith(a + Path.DirectorySeparatorChar, comparison);
    }

    private static void CheckPath(string path)
    {
        for (FileSystemInfo? item = Directory.Exists(path) ? new DirectoryInfo(path) : File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(Path.GetDirectoryName(path)!);
             item != null; item = Directory.GetParent(item.FullName))
            if (item.Exists) Require(!item.Attributes.HasFlag(FileAttributes.ReparsePoint), "RECOVERY_OPERATOR_AUDIT_STORAGE_NOT_PRIVATE");
    }

    private static byte[] ReadBytes(string path)
    {
        CheckPath(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(file.Length is > 0 and <= MaxBytes, "RECOVERY_OPERATOR_AUDIT_INVALID");
        var bytes = new byte[(int)file.Length]; file.ReadExactly(bytes); return bytes;
    }

    private static void Write(string path, byte[] bytes)
    {
        Require(bytes.Length is > 0 and <= MaxBytes, "RECOVERY_OPERATOR_AUDIT_INVALID");
        CheckPath(path);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes); file.Flush(flushToDisk: true);
    }

    private byte[] Protect<T>(string id, string kind, T value) => JsonSerializer.SerializeToUtf8Bytes(new Envelope(1,
        protection.CreateProtector("IVA.TenantRecovery.OperatorAudit.v1", id, kind).Protect(JsonSerializer.SerializeToUtf8Bytes(value))));

    private T Unprotect<T>(string id, string kind, byte[] bytes)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(bytes);
        Require(envelope is { Version: 1 }, "RECOVERY_OPERATOR_AUDIT_INVALID");
        return JsonSerializer.Deserialize<T>(protection.CreateProtector("IVA.TenantRecovery.OperatorAudit.v1", id, kind).Unprotect(envelope.Protected))
            ?? throw new TenantRecoveryException("RECOVERY_OPERATOR_AUDIT_INVALID");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static bool Match(string? value, string pattern) => value != null && value.Length <= 128
        && Regex.IsMatch(value, "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static bool HashValue(string? value) => Match(value, "[0-9a-f]{64}");
    private static bool CaseValue(string? value) => Match(value, "[a-z0-9][a-z0-9-]{0,63}");
    private static bool CodeValue(string? value) => Match(value, "[A-Z][A-Z0-9_]{0,99}");
    private static bool ArchiveValue(string? value, Guid tenant, string operation) => Match(value,
        (operation is "CompletePendingRetryArchive" or "PreparePendingRetryArchive" ? "retry-" : "resolved-") + tenant.ToString("N") + "-[0-9a-f]{32}");

    private static bool ValidOutcome(Intent intent, Outcome outcome)
    {
        if (intent.Operation == "PreparePendingRetryArchive")
            return outcome.ArchiveId == null
                && ((outcome.Status == "Prepared" && outcome.ErrorCode == null && ArchiveValue(outcome.PreparedArchiveId, intent.TenantId, intent.Operation))
                    || (outcome.Status == "ReviewRequired" && CodeValue(outcome.ErrorCode)))
                && (outcome.PreparedArchiveId == null || ArchiveValue(outcome.PreparedArchiveId, intent.TenantId, intent.Operation));
        return outcome.PreparedArchiveId == null
            && ((outcome.Status == "Completed" && outcome.ErrorCode == null && ArchiveValue(outcome.ArchiveId, intent.TenantId, intent.Operation))
                || (outcome.Status == "ReviewRequired" && CodeValue(outcome.ErrorCode)))
            && (outcome.ArchiveId == null || ArchiveValue(outcome.ArchiveId, intent.TenantId, intent.Operation));
    }
    private static void Require([DoesNotReturnIf(false)] bool condition, string code)
    {
        if (!condition) throw new TenantRecoveryException(code);
    }

    private sealed record Envelope(int Version, byte[] Protected);
    private sealed record Intent(int Version, string OperationId, string OwnerSha256, string CaseId, Guid TenantId,
        string ReceiptSha256, string JournalSha256, DateTimeOffset RequestedAtUtc, string Operation, bool OfflineAcknowledged, bool CompletionAcknowledged)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool PreparationAcknowledged { get; init; }
    }
    private sealed record Outcome(int Version, string OperationId, string IntentSha256, DateTimeOffset FinishedAtUtc, string Status, string? ErrorCode, string? ArchiveId)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? PreparedArchiveId { get; init; }
    }
}
