extern alias WebHost;

using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using Audit = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorAudit;
using OperatorOptions = WebHost::IVA.HotelManagement.Web.Services.TenantRecoveryOperatorOptions;
using Storage = WebHost::IVA.HotelManagement.Web.Services.PersistentStoragePaths;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [Theory]
    [InlineData("arguments")]
    [InlineData("oversized-input")]
    public async Task OperatorAuditProcessProbeRejectsUnsafeInvocationWithoutLeakingConfiguration(string scenario)
    {
        await RejectedAuditProbe(scenario == "oversized-input" ? new string('x', 16385) : null,
            scenario == "arguments" ? "unexpected" : null);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("remote-database")]
    [InlineData("demo-database")]
    public async Task OperatorAuditProcessProbeRejectsForbiddenDatabaseBeforeEvenWritingIntent(string scenario)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await PendingRetryArchive(exporter, package, target, false, true);
        var selected = await RetryCase(package, target);
        var keys = Path.Combine(target.Root, "operator-keys"); Directory.CreateDirectory(keys);
        var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.OperatorAuditProcessTests"));
        _ = provider.CreateProtector("synthetic-warmup").Protect("synthetic");
        await using var host = await RetryHost(selected, services => services.AddSingleton<IDataProtectionProvider>(provider));
        using var owner = host.Client(IsolatedSaasHost.PlatformHost); await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = await RetryApproval(owner, selected);
        string ownerId;
        using (var scope = host.Services.CreateScope())
            ownerId = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.Id;
        var connection = new NpgsqlConnectionStringBuilder(target.ConnectionString);
        if (scenario == "remote-database") connection.Host = "forbidden.example.test"; else connection.Database = "IVA_SaaS_Demo";
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host); var keyDigest = FilesDigest(keys);
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        // All paths/keys/package/owner approval are valid. Without the child DB guard, Begin would
        // create an intent and stop (before any target connection), causing this rejection test to fail.
        await RejectedAuditProbe(JsonSerializer.Serialize(new
        {
            Version = 1, connection.ConnectionString, TenantId = source.A, target.Root, Operation = "Retry", Point = "IntentFlushed",
            Token = Guid.NewGuid().ToString("N"), OwnerId = ownerId, ApprovalToken = approval
        }));
        Assert.Empty(Directory.GetFiles(auditRoot)); Assert.Equal(before, await EvidenceDigests(source, target));
        Assert.Equal(panel, await OperatorHostDigest(host)); Assert.Equal(keyDigest, FilesDigest(keys));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("Finalization", "IntentFlushed")]
    [InlineData("Finalization", "TargetArchivedBeforeOutcome")]
    [InlineData("Finalization", "OutcomeFlushedBeforeResponse")]
    [InlineData("Retry", "IntentFlushed")]
    [InlineData("Retry", "TargetArchivedBeforeOutcome")]
    [InlineData("Retry", "OutcomeFlushedBeforeResponse")]
    public async Task OperatorAuditOwnedProcessKillPreservesUnknownOrCompletedOutcomeAndExplicitRecovery(string operation, string point)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var retry = operation == "Retry";
        var reviewed = retry ? await PendingRetryArchive(exporter, package, target, false, true) : await PendingCompletion(exporter, package, target);
        var selected = retry ? await RetryCase(package, target) : await CompletionCase(package, target);
        var keys = Path.Combine(target.Root, "operator-keys"); Directory.CreateDirectory(keys);
        var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.OperatorAuditProcessTests"));
        _ = provider.CreateProtector("synthetic-warmup").Protect("synthetic");
        await using var host = await RetryHost(selected, services => services.AddSingleton<IDataProtectionProvider>(provider));
        using var owner = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(owner, IsolatedSaasHost.PlatformEmail);
        var approval = retry ? await RetryApproval(owner, selected) : await CompletionApproval(owner, selected);
        string ownerId;
        using (var scope = host.Services.CreateScope())
            ownerId = (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.Id;
        var auditRoot = host.Services.GetRequiredService<IOptions<OperatorOptions>>().Value.AuditRoot;
        Assert.Empty(Directory.GetFiles(auditRoot));
        var before = await EvidenceDigests(source, target); var panel = await OperatorHostDigest(host);
        var keyDigest = FilesDigest(keys); var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        var token = Guid.NewGuid().ToString("N");
        using var child = StartAuditProbe();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90)); var ct = timeout.Token;
        var archivedAtKill = point != "IntentFlushed"; var outcomeAtKill = point == "OutcomeFlushedBeforeResponse";
        var evidenceId = archivedAtKill ? reviewed.ArchiveId : "restore-" + source.A.ToString("N");
        var killed = false; string id; string auditAtCheckpoint; byte[] intentAtCheckpoint; byte[]? outcomeAtCheckpoint;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root, Operation = operation,
                Point = point, Token = token, OwnerId = ownerId, ApprovalToken = approval
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint" && message.GetProperty("Point").GetString() == point
                && message.GetProperty("Operation").GetString() == operation && message.GetProperty("Token").GetString() == token
                && message.GetProperty("ProcessId").GetInt32() == child.Id, "Owned operator audit child handshake did not match.");
            id = message.GetProperty("OperationId").GetString()!;
            Assert.Matches("\\A[0-9a-f]{32}\\z", id); Assert.False(child.HasExited);
            auditAtCheckpoint = FilesDigest(auditRoot);
            intentAtCheckpoint = await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".intent.json"), ct);
            outcomeAtCheckpoint = outcomeAtKill ? await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".outcome.json"), ct) : null;
            Assert.Equal(outcomeAtKill ? 2 : 1, Directory.GetFiles(auditRoot).Length);
            Assert.Equal(original, FilesDigest(Path.Combine(target.Work, evidenceId)));
            Assert.Equal(before[2], await target.Digest()); Assert.Equal(keyDigest, FilesDigest(keys));
            await AssertAuditProbeReleasedDatabase(target, token, ct);
            await using (var other = target.Context(target.B))
            {
                Assert.Equal(1, await other.Rooms.CountAsync(ct)); Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount, ct));
            }
            child.Kill(); killed = true; await child.WaitForExitAsync(ct); Assert.NotEqual(0, child.ExitCode);
            Assert.True((await child.StandardError.ReadToEndAsync(ct)).Length == 0, "Child diagnostics were suppressed.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await AssertAuditProbeReleasedDatabase(target, token, ct);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Assert.True(killed); Assert.Equal(auditAtCheckpoint, FilesDigest(auditRoot));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (!archivedAtKill || i != 5) Assert.Equal(before[i], after[i]);
        var options = host.Services.GetRequiredService<IOptions<OperatorOptions>>();
        var environment = host.Services.GetRequiredService<IWebHostEnvironment>(); var storage = host.Services.GetRequiredService<Storage>();
        var reopened = DataProtectionProvider.Create(new DirectoryInfo(keys), b => b.SetApplicationName("IVA.OperatorAuditProcessTests").DisableAutomaticKeyGeneration());
        var reader = new Audit(options, reopened, environment, storage);
        var record = reader.Read(id);
        Assert.Equal(retry ? "CompletePendingRetryArchive" : "CompletePendingFinalization", record.Operation);
        Assert.Equal(outcomeAtKill ? "Completed" : "PendingReview", record.Status);
        Assert.Equal(reviewed.ReceiptSha256, record.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, record.JournalSha256);
        Assert.Equal(source.A, record.TenantId); Assert.Equal(selected.Id, record.CaseId);
        Assert.Equal(outcomeAtKill ? reviewed.ArchiveId : null, record.ArchiveId);
        Assert.Equal(outcomeAtKill, record.FinishedAtUtc.HasValue);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ownerId))), record.OwnerSha256);
        var auditPath = "/Platform/Recovery/Audit/" + id;
        using (var response = await owner.GetAsync(auditPath))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
            var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
            Assert.Contains("data-check=\"audit-status\">" + (outcomeAtKill ? "Tamamlandı" : "Sonuç bilinmiyor; inceleme gerekli"), html);
            Assert.DoesNotContain("data-check=\"completion\"", html); Assert.DoesNotContain("data-check=\"retry-completion\"", html);
            foreach (var secret in new[] { approval, target.Root, selected.ConnectionString, ownerId, "SYNTHETIC-IDENTITY" }) Assert.DoesNotContain(secret, html);
        }
        Assert.Equal(record, reader.Read(id)); Assert.Equal(auditAtCheckpoint, FilesDigest(auditRoot));
        Assert.Equal(after, await EvidenceDigests(source, target)); Assert.Equal(panel, await OperatorHostDigest(host));
        var evidence = await ReadEvidence(exporter, package, target, evidenceId);
        Assert.Equal(archivedAtKill ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, evidence.State);
        Assert.Equal(reviewed.RecordedAtUtc, evidence.RecordedAtUtc);
        Assert.Equal(reviewed.ReceiptSha256, evidence.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, evidence.JournalSha256);
        Assert.Equal(retry, evidence.Current.DataEmpty); Assert.Equal(!retry, evidence.Current.DataMatchesPackage);
        string? secondId = null;
        if (!archivedAtKill)
        {
            if (retry) await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
            var fresh = retry ? await RetryApproval(owner, selected) : await CompletionApproval(owner, selected);
            using var response = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", retry ? RetryEndpoint : "/Platform/Recovery/CompletePendingFinalization",
                retry ? RetryFields(selected.Id, fresh) : CompletionFields(selected.Id, fresh));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var match = Regex.Match(await response.Content.ReadAsStringAsync(), "/Platform/Recovery/Audit/([0-9a-f]{32})");
            Assert.True(match.Success); secondId = match.Groups[1].Value; Assert.NotEqual(id, secondId);
            Assert.Equal("Completed", reader.Read(secondId).Status); Assert.Equal(record, reader.Read(id));
        }
        else
        {
            using var replay = await IsolatedSaasHost.PostAsync(owner, "/Platform/Recovery", retry ? RetryEndpoint : "/Platform/Recovery/CompletePendingFinalization",
                retry ? RetryFields(selected.Id, approval) : CompletionFields(selected.Id, approval));
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode); Assert.Contains("RESTORE_JOURNAL_REQUIRED", await replay.Content.ReadAsStringAsync());
            Assert.Equal(record, reader.Read(id)); // A new failed attempt cannot repair the old unknown/success record.
        }
        var beforeReconcile = FilesDigest(auditRoot);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        if (retry) Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        Assert.Equal(beforeReconcile, FilesDigest(auditRoot)); Assert.Equal(record, reader.Read(id));
        Assert.Equal(intentAtCheckpoint, await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".intent.json")));
        if (outcomeAtCheckpoint != null) Assert.Equal(outcomeAtCheckpoint, await File.ReadAllBytesAsync(Path.Combine(auditRoot, id + ".outcome.json")));
        else Assert.False(File.Exists(Path.Combine(auditRoot, id + ".outcome.json")));
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        if (retry)
        {
            Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
            Assert.Equal(before[4], FilesDigest(target.Uploads, target.TenantFiles));
        }
        else foreach (var i in new[] { 2, 4 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(panel, await OperatorHostDigest(host)); Assert.Equal(keyDigest, FilesDigest(keys));
        options.Value.Cases.Clear();
        using var history = await owner.GetAsync(auditPath); Assert.Equal(HttpStatusCode.OK, history.StatusCode); Assert.True(history.Headers.CacheControl?.NoStore);
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using var denied = await anonymous.GetAsync(auditPath); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        using var foreign = host.Client("unknown.localhost");
        using var outside = await foreign.GetAsync(auditPath); Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.Equal(beforeReconcile, FilesDigest(auditRoot)); Assert.Equal(final, await EvidenceDigests(source, target));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "operator-audit-process"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, operation + "-" + point + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-operator-audit-process-v1", measuredAtUtc = DateTimeOffset.UtcNow, operation, point,
            syntheticDataOnly = true, separateOwnedServiceProcessKilled = killed, challengePointPidMatched = true,
            targetArchivedAtKill = archivedAtKill, auditOutcomeAtKill = outcomeAtKill, auditStateAfterKill = record.Status,
            freshProviderAndOwnerHttpReadVerified = true, historyReadableAfterCaseRemoved = true, noAutomaticAuditRepair = true,
            noOwnedDatabaseSessionAtCheckpointOrAfterKill = true, otherTenantReadableWhileChildStopped = true,
            originalDecisionEvidenceTimeAndAuditBytesPreserved = true, explicitNewAttemptRequiredBeforeUnfinishedArchive = !archivedAtKill,
            separateNormalRestoreRequiredAndReconciled = retry, reexportRowsRelationsFilesAndFinancialTotalsReconciled = true,
            sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true, panelDatabaseUnchanged = true,
            secretsPathsGuestDataAndApprovalAbsentFromResponse = true, businessTables = 57, businessRows = 17, files = 2,
            fullHttpHostProcessKilled = false, partialWriteKillTested = false, postgresServerRestartTested = false,
            realNetworkResponseLossTested = false, powerLossDurabilityAccepted = false, automaticResumeImplemented = false,
            tenantActivated = false, productionAccepted = false, productionTenTenantCapacityAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static Process StartAuditProbe(string? argument = null)
    {
        var configuration = typeof(TenantRecoveryExportTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var executable = Path.Combine(FindRepo(), "IVA.HotelManagement.Tests.OperatorAuditProbe", "bin", configuration, "net10.0", "IVA.HotelManagement.Tests.OperatorAuditProbe.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = FindRepo()
        };
        start.ArgumentList.Add(executable); if (argument != null) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Owned audit probe could not start.");
    }

    private static async Task RejectedAuditProbe(string? input, string? argument = null)
    {
        using var child = StartAuditProbe(argument);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)); var ct = timeout.Token;
        try
        {
            if (input != null) await child.StandardInput.WriteLineAsync(input.AsMemory(), ct);
            child.StandardInput.Close();
            var output = await child.StandardOutput.ReadToEndAsync(ct); var errors = await child.StandardError.ReadToEndAsync(ct);
            await child.WaitForExitAsync(ct);
            Assert.Equal(1, child.ExitCode); Assert.Equal("ERROR PROBE_FAILED", output.Trim()); Assert.Empty(errors);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
    }

    private static async Task AssertAuditProbeReleasedDatabase(RestoreTarget target, string token, CancellationToken ct)
    {
        await using var observer = new NpgsqlConnection(target.ConnectionString); await observer.OpenAsync(ct);
        await using var sessions = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND application_name=@name", observer);
        sessions.Parameters.AddWithValue("name", "IVA.OperatorAuditProbe." + token); Assert.Equal(0L, await sessions.ExecuteScalarAsync(ct));
        var key = BitConverter.ToInt64(SHA256.HashData(target.A.ToByteArray()), 0);
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", observer);
        command.Parameters.AddWithValue("key", key); Assert.Equal(true, await command.ExecuteScalarAsync(ct));
        await using var release = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", observer);
        release.Parameters.AddWithValue("key", key); Assert.Equal(true, await release.ExecuteScalarAsync(ct));
    }
}
