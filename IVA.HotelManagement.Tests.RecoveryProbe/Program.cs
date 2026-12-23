using System.Data.Common;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

// Test-only child executable. It is referenced by Tests, never by Web. Configuration is sent on
// private stdin, never command-line arguments, environment variables, stdout or stderr.
try
{
    if (args.Length != 0) throw new InvalidOperationException();
    var text = new StringBuilder();
    while (true)
    {
        var character = Console.In.Read();
        if (character == '\n' || character == -1) break;
        if (text.Length >= 8192) throw new InvalidOperationException();
        text.Append((char)character);
    }
    var input = JsonSerializer.Deserialize<ProbeInput>(text.ToString()) ?? throw new InvalidOperationException();
    var connection = new NpgsqlConnectionStringBuilder(input.ConnectionString);
    var retryProbe = input.Point is "RetryDecisionRecorded" or "RetryFilesQuarantined" or "RetryLeaseArchived" or "RetryEvidenceArchived";
    var finalizationProbe = input.Point is "FinalizationDecisionRecorded" or "FinalizationEvidenceArchived";
    var completionProbe = input.Point is "CompletionEvidenceVerified" or "CompletionEvidenceArchived";
    var retryCompletionProbe = input.Point is "RetryCompletionEvidenceVerified" or "RetryCompletionEvidenceArchived";
    var retryPreparationProbe = input.Point is "RetryPreparationEvidenceVerified" or "RetryPreparationFilesQuarantined" or "RetryPreparationLeaseArchived";
    if (input.Version != 1 || input.TenantId == Guid.Empty || !Regex.IsMatch(input.Token, "^[0-9a-f]{32}$")
        || connection.Host is not ("localhost" or "127.0.0.1")
        || !Regex.IsMatch(connection.Database ?? "", "^IVA_TenantRecovery_[0-9a-f]{32}$")
        || (!retryProbe && !finalizationProbe && !completionProbe && !retryCompletionProbe && !retryPreparationProbe && input.Point is not ("DataVerified" or "FilesStaged" or "FilesPublished" or "BeforeCommit" or "AfterCommit"))
        || ((completionProbe || retryCompletionProbe || retryPreparationProbe) && (!Regex.IsMatch(input.ReceiptSha256 ?? "", "\\A[0-9a-f]{64}\\z")
            || !Regex.IsMatch(input.JournalSha256 ?? "", "\\A[0-9a-f]{64}\\z"))))
        throw new InvalidOperationException();
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.Root));
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), comparison)
        || !Regex.IsMatch(Path.GetFileName(root), "^iva-restore-[0-9a-f]{32}$") || !Directory.Exists(root))
        throw new InvalidOperationException();
    CheckAncestors(root);
    var keys = Path.Combine(root, "keys");
    var package = Path.Combine(root, "process-probe-package.bin");
    CheckAncestors(keys);
    if (!Directory.Exists(keys) || !File.Exists(package) || File.GetAttributes(package).HasFlag(FileAttributes.ReparsePoint)
        || new FileInfo(package).Length is <= 0 or > TenantRecoveryExport.MaxPackageBytes)
        throw new InvalidOperationException();
    var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.RecoveryTests").DisableAutomaticKeyGeneration());
    var checkpoint = new Checkpoint(input);
    await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql(input.ConnectionString).AddInterceptors(checkpoint).Options, new ProbeScope(input.TenantId));
    checkpoint.Context = db;
    await using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
    var exporter = new TenantRecoveryExport(provider);
    if (retryPreparationProbe)
        await exporter.PreparePendingRetryArchiveAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), input.ReceiptSha256!, input.JournalSha256!,
            offlineCopyAcknowledged: true, preparationAcknowledged: true, checkpoint);
    else if (retryCompletionProbe)
        await exporter.CompletePendingRetryArchiveAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), input.ReceiptSha256!, input.JournalSha256!,
            offlineCopyAcknowledged: true, completionAcknowledged: true, checkpoint);
    else if (completionProbe)
        await exporter.CompletePendingFinalizationAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), input.ReceiptSha256!, input.JournalSha256!,
            offlineCopyAcknowledged: true, completionAcknowledged: true, checkpoint);
    else if (retryProbe)
        await exporter.PrepareInterruptedOfflineRetryAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), offlineCopyAcknowledged: true, emptyResultRetryAcknowledged: true, checkpoint);
    else if (finalizationProbe)
        await exporter.FinalizeCommittedOfflineCopyAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), offlineCopyAcknowledged: true, committedResultAcknowledged: true, checkpoint);
    else
        await exporter.RestoreOfflineCopyAsync(db, stream, Path.Combine(root, "uploads"),
            Path.Combine(root, "private"), offlineCopyAcknowledged: true, checkpoint);
    // A valid probe always waits to be killed at its requested checkpoint; normal completion is a failure.
    Console.WriteLine("ERROR PROBE_DID_NOT_STOP");
    return 2;
}
catch
{
    // Provider errors can contain row values or private paths: never print exceptions/configuration.
    Console.WriteLine("ERROR PROBE_FAILED");
    return 1;
}

static void CheckAncestors(string path)
{
    for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
    {
        var attributes = File.GetAttributes(directory.FullName);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || !attributes.HasFlag(FileAttributes.Directory))
            throw new InvalidOperationException();
    }
}

internal sealed record ProbeInput(int Version, string ConnectionString, Guid TenantId, string Root, string Point, string Token,
    string? ReceiptSha256 = null, string? JournalSha256 = null);
internal sealed record ProbeScope(Guid Id) : ITenantContext
{
    public bool IsResolved => true;
    public TenantIdentity Tenant => new(Id, "synthetic-process", "Synthetic process probe");
    public TenantRole? Role => null;
    public string? UserId => null;
}

internal sealed class Checkpoint(ProbeInput input) : DbTransactionInterceptor, IProgress<TenantRecoveryPhase>, IProgress<TenantRecoveryRetryPhase>, IProgress<TenantRecoveryFinalizationPhase>, IProgress<TenantRecoveryCompletionPhase>, IProgress<TenantRecoveryRetryPreparationPhase>
{
    public ApplicationDbContext Context { get; set; } = null!;
    public void Report(TenantRecoveryPhase phase) { if (phase.ToString() == input.Point) Stop(); }
    public void Report(TenantRecoveryRetryPhase phase) { if ("Retry" + phase == input.Point) Stop(); }
    public void Report(TenantRecoveryFinalizationPhase phase) { if ("Finalization" + phase == input.Point) Stop(); }
    public void Report(TenantRecoveryCompletionPhase phase) { if ("Completion" + phase == input.Point || "RetryCompletion" + phase == input.Point) Stop(); }
    public void Report(TenantRecoveryRetryPreparationPhase phase) { if ("RetryPreparation" + phase == input.Point) Stop(); }
    public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (input.Point == "BeforeCommit") Stop();
        return ValueTask.FromResult(result);
    }
    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (input.Point == "AfterCommit") Stop();
        return Task.CompletedTask;
    }
    private void Stop()
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Event = "Checkpoint", input.Point, input.Token, ProcessId = Environment.ProcessId,
            BackendPid = ((NpgsqlConnection)Context.Database.GetDbConnection()).ProcessID
        }));
        Console.Out.Flush();
        // No exception, cancellation or graceful stop. The parent kills this exact OS process.
        using var wait = new ManualResetEvent(false);
        wait.WaitOne();
        throw new UnreachableException();
    }
}
