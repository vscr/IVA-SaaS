extern alias WebHost;

using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Npgsql;
using WebHost::IVA.HotelManagement.Web.Platform;
using WebHost::IVA.HotelManagement.Web.Services;

// Test-only service process, never referenced by Web. No HTTP listener, inherited configuration,
// workers or external clients. The parent sends the bounded configuration on private stdin only.
try
{
    if (args.Length != 0) throw new InvalidOperationException();
    var line = new StringBuilder();
    while (true)
    {
        var c = Console.In.Read();
        if (c is '\n' or -1) break;
        if (line.Length >= 16384) throw new InvalidOperationException();
        line.Append((char)c);
    }
    var input = JsonSerializer.Deserialize<ProbeInput>(line.ToString()) ?? throw new InvalidOperationException();
    var connection = new NpgsqlConnectionStringBuilder(input.ConnectionString);
    if (input.Version != 1 || input.TenantId == Guid.Empty || !Match(input.Token, "[0-9a-f]{32}")
        || !Match(input.OwnerId, "[a-zA-Z0-9-]{1,128}") || input.ApprovalToken is not { Length: > 0 and <= 4096 }
        || input.Operation is not ("Finalization" or "Retry")
        || input.Point is not ("IntentFlushed" or "TargetArchivedBeforeOutcome" or "OutcomeFlushedBeforeResponse")
        || connection.Host is not ("localhost" or "127.0.0.1") || !Match(connection.Database, "IVA_TenantRecovery_[0-9a-f]{32}"))
        throw new InvalidOperationException();
    var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.Root));
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), comparison)
        || !Match(Path.GetFileName(root), "iva-restore-[0-9a-f]{32}")) throw new InvalidOperationException();
    var keys = Path.Combine(root, "operator-keys");
    var auditRoot = Path.Combine(root, "operator-audit");
    var package = Path.Combine(root, "operator-package.bin");
    foreach (var path in new[] { root, keys, auditRoot, Path.Combine(root, "keys"), Path.Combine(root, "uploads"), Path.Combine(root, "private") })
        CheckDirectory(path);
    if (!File.Exists(package) || File.GetAttributes(package).HasFlag(FileAttributes.ReparsePoint)
        || new FileInfo(package).Length is <= 0 or > IVA.HotelManagement.Infrastructure.Services.Recovery.TenantRecoveryExport.MaxPackageBytes)
        throw new InvalidOperationException();
    var keyFiles = Directory.GetFiles(keys, "*.xml");
    if (keyFiles.Length is < 1 or > 64 || keyFiles.Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)
        || new FileInfo(p).Length is <= 0 or > 262144)) throw new InvalidOperationException();
    var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.OperatorAuditProcessTests").DisableAutomaticKeyGeneration());
    connection.ApplicationName = "IVA.OperatorAuditProbe." + input.Token;
    connection.Pooling = false;
    var selected = new TenantRecoveryOperatorCase
    {
        Id = "prova-01", TenantId = input.TenantId, ConnectionString = connection.ConnectionString,
        PackagePath = package, UploadsRoot = Path.Combine(root, "uploads"), WorkRoot = Path.Combine(root, "private"),
        KeyRingPath = Path.Combine(root, "keys"), KeyRingApplicationName = "IVA.RecoveryTests",
        EvidenceId = "restore-" + input.TenantId.ToString("N"),
        AllowPendingFinalizationCompletion = input.Operation == "Finalization", AllowPendingRetryArchiveCompletion = input.Operation == "Retry"
    };
    var options = Options.Create(new TenantRecoveryOperatorOptions
    {
        Enabled = true, EnablePendingFinalizationCompletion = input.Operation == "Finalization",
        EnablePendingRetryArchiveCompletion = input.Operation == "Retry", Cases = [selected], AuditRoot = auditRoot
    });
    var environment = new ProbeEnvironment { ContentRootPath = Path.Combine(root, "operator-app"), WebRootPath = Path.Combine(root, "operator-app", "wwwroot") };
    var storage = new PersistentStoragePaths(Path.Combine(root, "operator-storage"), keys);
    var audit = new CheckpointAudit(new TenantRecoveryOperatorAudit(options, provider, environment, storage), input);
    var authorization = new PlatformAuthorization(Options.Create(new PlatformOptions { Owners = ["platform@example.test"] }));
    var service = new TenantRecoveryOperator(options, authorization, provider, audit);
    var principal = new ClaimsPrincipal(new ClaimsIdentity([
        new Claim("amr", "mfa"),
        new Claim(ClaimTypes.Email, "platform@example.test"), new Claim(ClaimTypes.NameIdentifier, input.OwnerId)], "SyntheticProcess"));
    if (input.Operation == "Retry") await service.CompletePendingRetryArchiveAsync(principal, selected.Id, input.ApprovalToken, true, true);
    else await service.CompletePendingFinalizationAsync(principal, selected.Id, input.ApprovalToken, true, true);
    Console.WriteLine("ERROR PROBE_DID_NOT_STOP");
    return 2;
}
catch
{
    // Exceptions can contain credentials/paths/row values. Only a fixed diagnostic is permitted.
    Console.WriteLine("ERROR PROBE_FAILED");
    return 1;
}

static bool Match(string? value, string pattern) => value != null && Regex.IsMatch(value, "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
static void CheckDirectory(string path)
{
    if (!Directory.Exists(path)) throw new InvalidOperationException();
    for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
        if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException();
}

internal sealed record ProbeInput(int Version, string ConnectionString, Guid TenantId, string Root, string Operation,
    string Point, string Token, string OwnerId, string ApprovalToken);

internal sealed class CheckpointAudit(ITenantRecoveryOperatorAudit inner, ProbeInput input) : ITenantRecoveryOperatorAudit
{
    public TenantRecoveryAuditAttempt Begin(TenantRecoveryOperatorCase selected, string owner, string receipt, string journal)
        => Begun(inner.Begin(selected, owner, receipt, journal));
    public TenantRecoveryAuditAttempt BeginRetryArchive(TenantRecoveryOperatorCase selected, string owner, string receipt, string journal)
        => Begun(inner.BeginRetryArchive(selected, owner, receipt, journal));
    private TenantRecoveryAuditAttempt Begun(TenantRecoveryAuditAttempt attempt)
    {
        Stop("IntentFlushed", attempt.OperationId);
        return attempt;
    }
    public TenantRecoveryAuditRecord Finish(TenantRecoveryAuditAttempt attempt, string? code, string? archive)
    {
        if (code != null || archive == null) throw new InvalidOperationException();
        Stop("TargetArchivedBeforeOutcome", attempt.OperationId);
        var record = inner.Finish(attempt, code, archive);
        Stop("OutcomeFlushedBeforeResponse", attempt.OperationId);
        return record;
    }
    public TenantRecoveryAuditRecord Read(string id) => inner.Read(id);
    private void Stop(string point, string id)
    {
        if (input.Point != point) return;
        Console.WriteLine(JsonSerializer.Serialize(new { Event = "Checkpoint", input.Point, input.Operation, input.Token, ProcessId = Environment.ProcessId, OperationId = id }));
        Console.Out.Flush();
        using var wait = new ManualResetEvent(false);
        wait.WaitOne(); // Parent kills this exact OS process; no graceful unwind or injected exception.
        throw new UnreachableException();
    }
}

internal sealed class ProbeEnvironment : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "SyntheticOperatorAuditProbe";
    public string EnvironmentName { get; set; } = "Development";
    public string ContentRootPath { get; set; } = "";
    public string WebRootPath { get; set; } = "";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}
