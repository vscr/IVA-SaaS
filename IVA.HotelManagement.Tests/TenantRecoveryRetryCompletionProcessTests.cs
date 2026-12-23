using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceVerified, true)]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceVerified, false)]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceArchived, true)]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceArchived, false)]
    public async Task PendingRetryArchiveCompletionProcessKillPreservesEvidenceAndSeparateRestoreBoundary(TenantRecoveryCompletionPhase point, bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, false, oldLease);
        var before = await EvidenceDigests(source, target);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        await using (var file = new FileStream(Path.Combine(target.Root, "process-probe-package.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await package.WriteToAsync(file); file.Flush(true);
        }
        var token = Guid.NewGuid().ToString("N");
        var configuration = typeof(TenantRecoveryExportTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var executable = Path.Combine(FindRepo(), "IVA.HotelManagement.Tests.RecoveryProbe", "bin", configuration, "net10.0", "IVA.HotelManagement.Tests.RecoveryProbe.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = FindRepo()
        };
        start.ArgumentList.Add(executable);
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var complete = point == TenantRecoveryCompletionPhase.EvidenceArchived;
        var evidenceId = complete ? reviewed.ArchiveId : "restore-" + source.A.ToString("N");
        var killed = false;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root,
                Point = "RetryCompletion" + point, Token = token, reviewed.ReceiptSha256, reviewed.JournalSha256
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint" && message.GetProperty("Point").GetString() == "RetryCompletion" + point
                && message.GetProperty("Token").GetString() == token && message.GetProperty("ProcessId").GetInt32() == child.Id,
                "Owned retry completion child handshake did not match.");
            var backend = message.GetProperty("BackendPid").GetInt32();
            Assert.False(child.HasExited);
            Assert.Equal(before[2], await target.Digest());
            await using (var observer = new NpgsqlConnection(target.ConnectionString))
            {
                await observer.OpenAsync(ct);
                await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", observer);
                command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
                Assert.Equal(false, await command.ExecuteScalarAsync(ct));
            }
            await using (var other = target.Context(target.B))
            {
                Assert.Equal(1, await other.Rooms.CountAsync(ct));
                Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount, ct));
            }
            Assert.False(File.Exists(Path.Combine(target.Work, source.A.ToString("N") + ".lock")));
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => ReadEvidence(exporter, package, target, evidenceId));
            await Error(complete ? "RESTORE_BUSY_OR_INTERRUPTED" : "RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
            child.Kill(); killed = true;
            await child.WaitForExitAsync(ct);
            Assert.NotEqual(0, child.ExitCode);
            Assert.True((await child.StandardError.ReadToEndAsync(ct)).Length == 0, "Child diagnostics were suppressed.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await WaitForOwnedBackendExit(target, backend, ct);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Assert.True(killed);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, evidenceId)));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (!complete || i != 5) Assert.Equal(before[i], after[i]);
        var evidence = await ReadEvidence(exporter, package, target, evidenceId);
        Assert.Equal(complete ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, evidence.State);
        Assert.Equal(reviewed.RecordedAtUtc, evidence.RecordedAtUtc);
        Assert.Equal(reviewed.ReceiptSha256, evidence.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, evidence.JournalSha256);
        Assert.True(evidence.ReceiptAuthenticated && evidence.Current.DataEmpty && evidence.Current.StagedFilesMatch);
        Assert.False(evidence.Current.DestinationExists || evidence.RootLeasePresent || evidence.AutomaticResumeAllowed);
        Assert.Equal(oldLease, evidence.ArchivedLeasePresent);
        if (oldLease) Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(Path.Combine(target.Work, evidenceId, "previous-lease")));
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => FinalizeRestore(exporter, package, target));
        if (!complete) await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
        Assert.Equal(after, await EvidenceDigests(source, target));
        if (!complete) Assert.Equal(reviewed.ArchiveId, (await CompleteRetryArchive(exporter, package, target, reviewed)).ArchiveId);
        await Error("RESTORE_JOURNAL_REQUIRED", () => CompleteRetryArchive(exporter, package, target, reviewed));
        var archive = Path.Combine(target.Work, reviewed.ArchiveId);
        Assert.Equal(original, FilesDigest(archive));
        var archived = await ReadEvidence(exporter, package, target, reviewed.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, archived.State);
        Assert.Equal(reviewed.RecordedAtUtc, archived.RecordedAtUtc);
        Assert.True(archived.Current.DataEmpty); Assert.False(archived.Current.DestinationExists);
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(original, FilesDigest(archive));
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(before[4], FilesDigest(target.Uploads, target.TenantFiles));
        var history = await ReadEvidence(exporter, package, target, reviewed.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, history.State);
        Assert.True(history.Current.DataMatchesPackage); Assert.False(history.Current.DataEmpty);
        Assert.Equal(reviewed.RecordedAtUtc, history.RecordedAtUtc);
        Assert.Equal(final, await EvidenceDigests(source, target));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "retry-completion-process"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"process-{point}-{oldLease}.json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-retry-completion-process-v1", measuredAtUtc = DateTimeOffset.UtcNow, point = point.ToString(), oldLease,
            syntheticDataOnly = true, separateOwnedOsProcessKilled = killed, ownedBackendExited = true,
            sessionLockHeldAcrossCheckpoint = true, otherTenantReadableWhileChildStopped = true,
            rootLeaseAbsentAndArchivedLeasePreserved = true, originalReceiptJournalFilesLeaseAndTimePreserved = true,
            stateAfterKill = evidence.State.ToString(), separateExplicitCompletionAfterReview = !complete,
            normalRestoreBlockedUntilChildExit = true, normalRestoreSeparatelyRevalidatedAndReconciled = true,
            sourceOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true, businessTables = evidence.Current.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, readOnlyInspectionAndReplayRejectionsPreservedEvidence = true,
            automaticResumeImplemented = false, tenantActivated = false, postgresServerRestartTested = false,
            realNetworkResponseLossTested = false, powerLossDurabilityAccepted = false, crashRecoveryAccepted = false, productionAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
