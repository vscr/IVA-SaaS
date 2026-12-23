extern alias WebHost;

using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Xunit;
using Audit = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorAudit;
using OperatorCase = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorCase;
using OperatorOptions = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorOptions;
using Storage = WebHost::IVA.HotelManagement.Web.Services.PersistentStoragePaths;
using Operator = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperator;
using OwnerAuthorization = WebHost::IVA.HotelManagement.Web.Platform.PlatformAuthorization;
using OwnerOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions;

namespace IVA.HotelManagement.Tests;

public sealed class TenantRecoveryOperatorAuditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuditPreparationCannotCompleteAnArchiveOrUseLegacyFinish(bool failed)
    {
        using var f = new AuditFiles(); var service = f.Service();
        var old = f.Begin(service);
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => service.FinishRetryPreparation(old, null, f.Archive)).Code);
        var attempt = service.BeginRetryPreparation(f.Case, new string('a', 64), new string('b', 64), new string('c', 64));
        var pending = f.Service().Read(attempt.OperationId);
        Assert.Equal("PreparePendingRetryArchive", pending.Operation); Assert.Equal("PendingReview", pending.Status);
        Assert.Null(pending.ArchiveId); Assert.Null(pending.PreparedArchiveId);
        var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => service.Finish(attempt, null, f.Archive)).Code);
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => service.FinishRetryPreparation(attempt, null, f.Archive)).Code);
        Assert.Equal(before, f.Digest());
        var planned = "retry-" + f.Case.TenantId.ToString("N") + "-" + new string('d', 32);
        var record = service.FinishRetryPreparation(attempt, failed ? "RESTORE_RETRY_PREPARATION_MATCH_REQUIRED" : null, failed ? null : planned);
        Assert.Equal(failed ? "ReviewRequired" : "Prepared", record.Status); Assert.Null(record.ArchiveId);
        Assert.Equal(failed ? null : planned, record.PreparedArchiveId);
        Assert.Equal(record, f.Service().Read(attempt.OperationId));
        before = f.Digest(); Assert.Throws<TenantRecoveryException>(() => service.FinishRetryPreparation(attempt, null, planned));
        Assert.Equal(before, f.Digest());
        Assert.Equal("Completed", service.Finish(old, null, f.Archive).Status);
    }

    [Fact]
    public void AuditLegacyPayloadShapeRemainsReadableWithoutPreparationFields()
    {
        using var f = new AuditFiles(); var attempt = f.Begin(); var record = f.Service().Finish(attempt, null, f.Archive);
        var provider = DataProtectionProvider.Create(new DirectoryInfo(f.Storage.DataProtectionKeysPath), b => b.SetApplicationName("IVA.OperatorAuditTests").DisableAutomaticKeyGeneration());
        foreach (var kind in new[] { "intent", "outcome" })
        {
            using var envelope = JsonDocument.Parse(File.ReadAllBytes(f.Path(attempt.OperationId, kind)));
            using var plain = JsonDocument.Parse(provider.CreateProtector("IVA.TenantRecovery.OperatorAudit.v1", attempt.OperationId, kind)
                .Unprotect(envelope.RootElement.GetProperty("Protected").GetBytesFromBase64()));
            Assert.False(plain.RootElement.TryGetProperty(kind == "intent" ? "PreparationAcknowledged" : "PreparedArchiveId", out _));
        }
        Assert.Equal(record, f.Service().Read(attempt.OperationId));
    }

    [Theory]
    [InlineData("completed-status")]
    [InlineData("archive-id")]
    [InlineData("preparation-ack")]
    [InlineData("completion-ack")]
    public void AuditPreparationReaderRejectsContradictoryAuthenticatedSemanticsWithoutRepair(string scenario)
    {
        using var f = new AuditFiles(); var service = f.Service();
        var attempt = service.BeginRetryPreparation(f.Case, new string('a', 64), new string('b', 64), new string('c', 64));
        service.FinishRetryPreparation(attempt, null, "retry-" + f.Case.TenantId.ToString("N") + "-" + new string('d', 32));
        var kind = scenario.EndsWith("-ack", StringComparison.Ordinal) ? "intent" : "outcome";
        var provider = DataProtectionProvider.Create(new DirectoryInfo(f.Storage.DataProtectionKeysPath), b => b.SetApplicationName("IVA.OperatorAuditTests").DisableAutomaticKeyGeneration());
        var protector = provider.CreateProtector("IVA.TenantRecovery.OperatorAudit.v1", attempt.OperationId, kind);
        using var envelope = JsonDocument.Parse(File.ReadAllBytes(f.Path(attempt.OperationId, kind)));
        var node = JsonNode.Parse(protector.Unprotect(envelope.RootElement.GetProperty("Protected").GetBytesFromBase64()))!.AsObject();
        if (scenario == "completed-status") node["Status"] = "Completed";
        if (scenario == "archive-id") node["ArchiveId"] = "retry-" + f.Case.TenantId.ToString("N") + "-" + new string('d', 32);
        if (scenario == "preparation-ack") node["PreparationAcknowledged"] = false;
        if (scenario == "completion-ack") node["CompletionAcknowledged"] = true;
        File.WriteAllBytes(f.Path(attempt.OperationId, kind), JsonSerializer.SerializeToUtf8Bytes(new { Version = 1, Protected = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(node)) }));
        var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => service.Read(attempt.OperationId)).Code);
        Assert.Equal(before, f.Digest());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AuditOperationSeparatesRetryAndFinalizationArchivePrefixesAndRetainsHistory(bool retry)
    {
        using var f = new AuditFiles();
        var service = f.Service();
        var attempt = retry ? service.BeginRetryArchive(f.Case, new string('a', 64), new string('b', 64), new string('c', 64)) : f.Begin(service);
        var prefix = retry ? "retry-" : "resolved-";
        var wrong = (retry ? "resolved-" : "retry-") + f.Case.TenantId.ToString("N") + "-" + new string('d', 32);
        var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => service.Finish(attempt, null, wrong)).Code);
        Assert.Equal(before, f.Digest()); Assert.Single(Directory.GetFiles(f.AuditRoot));
        var result = service.Finish(attempt, null, prefix + f.Case.TenantId.ToString("N") + "-" + new string('d', 32));
        Assert.Equal(retry ? "CompletePendingRetryArchive" : "CompletePendingFinalization", result.Operation);
        Assert.Equal("Completed", result.Status);
        Assert.Equal(result, f.Service().Read(attempt.OperationId));
        Assert.Equal(2, Directory.GetFiles(f.AuditRoot).Length);
    }

    [Fact]
    public void AuditPersistsAcrossProviderRecreationAndBindsActorCaseEvidenceAndResult()
    {
        using var f = new AuditFiles();
        var attempt = f.Begin();
        var intent = File.ReadAllBytes(f.Path(attempt.OperationId, "intent"));
        var record = f.Service().Finish(attempt, null, f.Archive);
        Assert.Equal("Completed", record.Status); Assert.Equal(new string('a', 64), record.OwnerSha256);
        Assert.Equal(f.Case.Id, record.CaseId); Assert.Equal(f.Case.TenantId, record.TenantId);
        Assert.Equal(new string('b', 64), record.ReceiptSha256); Assert.Equal(new string('c', 64), record.JournalSha256);
        Assert.True(record.FinishedAtUtc >= record.RequestedAtUtc); Assert.True(record.ReadOnly); Assert.False(record.ProductionAccepted);
        Assert.Equal(record, f.Service().Read(attempt.OperationId));
        Assert.Equal(intent, File.ReadAllBytes(f.Path(attempt.OperationId, "intent")));
        var bytes = File.ReadAllText(f.Path(attempt.OperationId, "intent"));
        Assert.DoesNotContain(f.Case.Id, bytes); Assert.DoesNotContain(record.OwnerSha256, bytes);
        Assert.DoesNotContain(f.Root, bytes); Assert.DoesNotContain("SYNTHETIC-PRIVATE", bytes);
        var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => f.Service("wrong-application").Read(attempt.OperationId)).Code);
        Assert.Equal(before, f.Digest());
    }

    [Fact]
    public void AuditIntentWithoutOutcomeRemainsUnknownAndReadDoesNotCreateOrRepairFiles()
    {
        using var f = new AuditFiles(); var attempt = f.Begin(); var before = f.Digest();
        var record = f.Service().Read(attempt.OperationId);
        Assert.Equal("PendingReview", record.Status); Assert.Null(record.FinishedAtUtc); Assert.Null(record.ArchiveId);
        Assert.Equal(before, f.Digest()); Assert.Single(Directory.GetFiles(f.AuditRoot));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("public")]
    [InlineData("uploads")]
    [InlineData("keys")]
    [InlineData("target-work")]
    [InlineData("parent")]
    public void AuditRejectsUnconfiguredMissingOrOverlappingStorageWithoutCreatingIt(string scenario)
    {
        using var f = new AuditFiles();
        f.Options.AuditRoot = scenario switch
        {
            "missing" => System.IO.Path.Combine(f.Root, "not-created"), "relative" => "relative-audit",
            "public" => f.Environment.WebRootPath, "uploads" => f.Storage.UploadsPath,
            "keys" => f.Storage.DataProtectionKeysPath, "target-work" => f.Case.WorkRoot, _ => f.Root
        };
        var before = f.Digest(); Assert.Throws<TenantRecoveryException>(() => f.Begin()); Assert.Equal(before, f.Digest());
        Assert.False(Directory.Exists(System.IO.Path.Combine(f.Root, "not-created")));
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("outcome")]
    [InlineData("binding")]
    [InlineData("swapped")]
    [InlineData("partial")]
    [InlineData("oversized")]
    public void AuditRejectsTamperingSwappedPartialOrOversizedRecordsWithoutRepair(string scenario)
    {
        using var f = new AuditFiles(); var first = f.Begin(); f.Service().Finish(first, null, f.Archive);
        var path = f.Path(first.OperationId, scenario == "outcome" || scenario == "swapped" ? "outcome" : "intent");
        if (scenario == "binding") File.AppendAllText(path, " ");
        else if (scenario == "partial") File.WriteAllText(path, "{");
        else if (scenario == "oversized") File.WriteAllBytes(path, new byte[16385]);
        else if (scenario == "swapped")
        {
            var second = f.Begin(); f.Service().Finish(second, "RESTORE_COMPLETION_MATCH_REQUIRED", null);
            File.Copy(f.Path(second.OperationId, "outcome"), path, true);
        }
        else { var bytes = File.ReadAllBytes(path); bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(path, bytes); }
        var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_INVALID", Assert.Throws<TenantRecoveryException>(() => f.Service().Read(first.OperationId)).Code);
        Assert.Equal(before, f.Digest());
    }

    [Fact]
    public async Task AuditConcurrentAttemptsAreIndependentAndExistingOutcomesCannotBeOverwritten()
    {
        using var f = new AuditFiles(); var service = f.Service();
        var records = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            var attempt = f.Begin(service); return (attempt, service.Finish(attempt, "RESTORE_COMPLETION_MATCH_REQUIRED", null));
        })));
        Assert.Equal(12, records.Select(r => r.attempt.OperationId).Distinct().Count());
        Assert.Equal(24, Directory.GetFiles(f.AuditRoot).Length);
        var before = f.Digest();
        Assert.Throws<TenantRecoveryException>(() => service.Finish(records[0].attempt, null, f.Archive));
        Assert.Equal(before, f.Digest());
        foreach (var entry in records) Assert.Equal("ReviewRequired", service.Read(entry.attempt.OperationId).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AuditRejectsLinkedRootOrAncestor(bool parentLink)
    {
        using var f = new AuditFiles();
        var target = System.IO.Path.Combine(f.Root, "link-target"); Directory.CreateDirectory(System.IO.Path.Combine(target, "child"));
        var link = System.IO.Path.Combine(f.Root, "audit-link");
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"", UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, target);
        try
        {
            f.Options.AuditRoot = parentLink ? System.IO.Path.Combine(link, "child") : link;
            Assert.Equal("RECOVERY_OPERATOR_AUDIT_STORAGE_NOT_PRIVATE", Assert.Throws<TenantRecoveryException>(() => f.Begin()).Code);
            Assert.Empty(Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("")]
    public void AuditReaderRejectsHttpPathSelection(string id)
    {
        using var f = new AuditFiles(); var before = f.Digest();
        Assert.Equal("RECOVERY_OPERATOR_AUDIT_ID_INVALID", Assert.Throws<TenantRecoveryException>(() => f.Service().Read(id)).Code);
        Assert.Equal(before, f.Digest());
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("hotel-owner")]
    [InlineData("disabled")]
    public void AuditReaderServiceAuthorizesBeforeStorage(string scenario)
    {
        var service = new Operator(Options.Create(new OperatorOptions { Enabled = scenario != "disabled" }),
            new OwnerAuthorization(Options.Create(new OwnerOptions { Owners = [IsolatedSaasHost.PlatformEmail] })));
        var identity = new ClaimsIdentity([new Claim("amr", "mfa"), new Claim(ClaimTypes.Email, scenario == "hotel-owner" ? "hotel@example.test" : IsolatedSaasHost.PlatformEmail),
            new Claim(ClaimTypes.Role, "Owner")], scenario == "anonymous" ? null : "Synthetic");
        Assert.Equal(scenario == "disabled" ? "RECOVERY_OPERATOR_DISABLED" : "RECOVERY_OPERATOR_FORBIDDEN", service.ReadAudit(new(identity), "../other").ErrorCode);
    }

    private sealed class AuditFiles : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "iva-operator-audit-" + Guid.NewGuid().ToString("N"));
        public string AuditRoot => System.IO.Path.Combine(Root, "audit");
        public OperatorOptions Options { get; }
        public OperatorCase Case { get; }
        public TestEnvironment Environment { get; }
        public Storage Storage { get; }
        public string Archive => "resolved-" + Case.TenantId.ToString("N") + "-" + new string('d', 32);
        public AuditFiles()
        {
            Environment = new() { ContentRootPath = System.IO.Path.Combine(Root, "app"), WebRootPath = System.IO.Path.Combine(Root, "app", "wwwroot") };
            Storage = new(System.IO.Path.Combine(Root, "uploads"), System.IO.Path.Combine(Root, "keys"));
            Case = new() { Id = "prova-01", TenantId = Guid.NewGuid(), PackagePath = System.IO.Path.Combine(Root, "target", "package.bin"),
                UploadsRoot = System.IO.Path.Combine(Root, "target", "uploads"), WorkRoot = System.IO.Path.Combine(Root, "target", "work"), KeyRingPath = System.IO.Path.Combine(Root, "target", "keys") };
            Options = new() { AuditRoot = AuditRoot, Cases = [Case] };
            foreach (var dir in new[] { AuditRoot, Environment.WebRootPath, Storage.UploadsPath, Storage.DataProtectionKeysPath, Case.UploadsRoot, Case.WorkRoot, Case.KeyRingPath }) Directory.CreateDirectory(dir);
        }
        public Audit Service(string app = "IVA.OperatorAuditTests") => new(Microsoft.Extensions.Options.Options.Create(Options),
            DataProtectionProvider.Create(new DirectoryInfo(Storage.DataProtectionKeysPath), b => b.SetApplicationName(app)), Environment, Storage);
        public WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryAuditAttempt Begin(Audit? service = null) =>
            (service ?? Service()).Begin(Case, new string('a', 64), new string('b', 64), new string('c', 64));
        public string Path(string id, string kind) => System.IO.Path.Combine(AuditRoot, id + "." + kind + ".json");
        public string Digest() => string.Join('\n', Directory.EnumerateFiles(AuditRoot).Order().Select(p => System.IO.Path.GetFileName(p) + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))));
        public void Dispose()
        {
            Assert.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), System.IO.Path.GetFullPath(Root));
            Directory.Delete(Root, true);
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Synthetic";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
