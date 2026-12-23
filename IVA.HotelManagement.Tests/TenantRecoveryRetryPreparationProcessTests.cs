using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryRetryPreparationPhase.EvidenceVerified, false, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.EvidenceVerified, false, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.EvidenceVerified, true, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.FilesQuarantined, false, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.FilesQuarantined, false, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.FilesQuarantined, true, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.LeaseArchived, false, false)]
    [InlineData(TenantRecoveryRetryPreparationPhase.LeaseArchived, false, true)]
    [InlineData(TenantRecoveryRetryPreparationPhase.LeaseArchived, true, true)]
    public async Task PendingRetryPreparationProcessKillPreservesFilesLeaseAndSeparateArchiveBoundary(
        TenantRecoveryRetryPreparationPhase point, bool initiallyStaged, bool oldLease)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingRetryArchive(exporter, package, target, initiallyStaged, oldLease,
            initiallyStaged ? TenantRecoveryRetryPhase.FilesQuarantined : TenantRecoveryRetryPhase.DecisionRecorded);
        var operation = Path.GetDirectoryName(JournalPath(target))!;
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        var receipt = await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json"));
        var journalTime = File.GetLastWriteTimeUtc(JournalPath(target));
        var receiptTime = File.GetLastWriteTimeUtc(Path.Combine(operation, "retry.json"));
        var expectedFiles = FilesDigest(source.TenantFiles(source.A));
        var otherUploads = FilesDigest(target.Uploads, target.TenantFiles);
        var before = await EvidenceDigests(source, target);
        await using (var file = new FileStream(Path.Combine(target.Root, "process-probe-package.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await package.WriteToAsync(file); file.Flush(true);
        }
        var token = Guid.NewGuid().ToString("N");
        using var child = Process.Start(RecoveryPreparationProbeStart())!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var published = !initiallyStaged && point == TenantRecoveryRetryPreparationPhase.EvidenceVerified;
        var rootLease = oldLease && point != TenantRecoveryRetryPreparationPhase.LeaseArchived;
        var preparationRequired = published || rootLease;
        var killed = false;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root,
                Point = "RetryPreparation" + point, Token = token, reviewed.ReceiptSha256, reviewed.JournalSha256
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint"
                && message.GetProperty("Point").GetString() == "RetryPreparation" + point
                && message.GetProperty("Token").GetString() == token && message.GetProperty("ProcessId").GetInt32() == child.Id,
                "Owned preparation child handshake did not match.");
            var backend = message.GetProperty("BackendPid").GetInt32();
            Assert.False(child.HasExited);
            await using (var observer = new NpgsqlConnection(target.ConnectionString))
            {
                await observer.OpenAsync(ct);
                await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", observer);
                command.Parameters.AddWithValue("key", BitConverter.ToInt64(SHA256.HashData(source.A.ToByteArray()), 0));
                Assert.Equal(false, await command.ExecuteScalarAsync(ct));
            }
            if (rootLease)
                Assert.Throws<IOException>(() => { using var lease = new FileStream(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), FileMode.Open, FileAccess.Read, FileShare.None); });
            await using (var other = target.Context(target.B))
            {
                Assert.Equal(1, await other.Rooms.CountAsync(ct));
                Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount, ct));
            }
            Assert.Equal(before[2], await target.Digest());
            Assert.Equal(published, Directory.Exists(target.TenantFiles));
            Assert.Equal(!published, Directory.Exists(Path.Combine(operation, "files")));
            Assert.Equal(expectedFiles, FilesDigest(published ? target.TenantFiles : Path.Combine(operation, "files")));
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => ReadEvidence(exporter, package, target, "restore-" + source.A.ToString("N")));
            await Error(published ? "TARGET_FILES_NOT_EMPTY" : rootLease ? "RESTORE_BUSY_OR_INTERRUPTED" : "RESTORE_RECONCILIATION_REQUIRED",
                () => Restore(exporter, package, target));
            child.Kill(); killed = true;
            await child.WaitForExitAsync(ct);
            Assert.NotEqual(0, child.ExitCode);
            Assert.True((await child.StandardError.ReadToEndAsync(ct)).Length == 0, "Child diagnostics were suppressed.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await WaitForOwnedBackendExit(target, backend, ct);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Assert.True(killed);
        exporter = new TenantRecoveryExport(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(target.Root, "keys")),
            builder => builder.SetApplicationName("IVA.RecoveryTests").DisableAutomaticKeyGeneration()));
        var evidence = await ReadEvidence(exporter, package, target, "restore-" + source.A.ToString("N"));
        Assert.Equal(TenantRecoveryEvidenceState.PendingArchiveVerified, evidence.State);
        Assert.Equal(reviewed.RecordedAtUtc, evidence.RecordedAtUtc);
        Assert.Equal(reviewed.ReceiptSha256, evidence.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, evidence.JournalSha256);
        Assert.Equal(journal, await File.ReadAllBytesAsync(JournalPath(target)));
        Assert.Equal(receipt, await File.ReadAllBytesAsync(Path.Combine(operation, "retry.json")));
        Assert.Equal(journalTime, File.GetLastWriteTimeUtc(JournalPath(target)));
        Assert.Equal(receiptTime, File.GetLastWriteTimeUtc(Path.Combine(operation, "retry.json")));
        Assert.Equal(rootLease, evidence.RootLeasePresent);
        Assert.Equal(oldLease && !rootLease, evidence.ArchivedLeasePresent);
        if (oldLease) Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(rootLease
            ? Path.Combine(target.Work, source.A.ToString("N") + ".lock") : Path.Combine(operation, "previous-lease")));
        Assert.True(evidence.Current.DataEmpty); Assert.False(evidence.AutomaticResumeAllowed);
        Assert.Equal(published, evidence.Current.DestinationExists);
        Assert.Equal(expectedFiles, FilesDigest(published ? target.TenantFiles : Path.Combine(operation, "files")));
        Assert.False(Directory.Exists(Path.Combine(target.Work, reviewed.ArchiveId)));
        var after = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 2, 3, 6 }) Assert.Equal(before[i], after[i]);
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles));
        await Error("RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
        await Error("RESTORE_JOURNAL_INCOMPLETE", () => FinalizeRestore(exporter, package, target));
        if (preparationRequired)
        {
            await Error("RESTORE_RETRY_COMPLETION_MATCH_REQUIRED", () => CompleteRetryArchive(exporter, package, target, evidence));
            Assert.Equal(after, await EvidenceDigests(source, target));
            await PreparePendingRetry(exporter, package, target, evidence);
        }
        else
        {
            await Error("RESTORE_RETRY_PREPARATION_MATCH_REQUIRED", () => PreparePendingRetry(exporter, package, target, evidence));
            Assert.Equal(after, await EvidenceDigests(source, target));
        }
        var prepared = await ReadEvidence(exporter, package, target, "restore-" + source.A.ToString("N"));
        Assert.Equal(TenantRecoveryEvidenceState.PendingArchiveVerified, prepared.State);
        Assert.True(prepared.Current.StagedFilesMatch); Assert.False(prepared.RootLeasePresent || prepared.Current.DestinationExists);
        Assert.Equal(oldLease, prepared.ArchivedLeasePresent);
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => Restore(exporter, package, target));
        var preserved = FilesDigest(operation);
        Assert.Equal(reviewed.ArchiveId, (await CompleteRetryArchive(exporter, package, target, prepared)).ArchiveId);
        await Error("RESTORE_JOURNAL_REQUIRED", () => PreparePendingRetry(exporter, package, target, prepared));
        var archive = Path.Combine(target.Work, reviewed.ArchiveId);
        Assert.Equal(preserved, FilesDigest(archive));
        Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(preserved, FilesDigest(archive));
        var history = await ReadEvidence(exporter, package, target, reviewed.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, history.State);
        Assert.Equal(reviewed.RecordedAtUtc, history.RecordedAtUtc);
        var final = await EvidenceDigests(source, target);
        foreach (var i in new[] { 0, 1, 3, 6 }) Assert.Equal(before[i], final[i]);
        Assert.Equal(before[2], await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(otherUploads, FilesDigest(target.Uploads, target.TenantFiles));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "retry-preparation-process"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, $"process-{point}-{initiallyStaged}-{oldLease}.json"), JsonSerializer.Serialize(new
        {
            format = "iva-pending-retry-preparation-process-v1", measuredAtUtc = DateTimeOffset.UtcNow, point = point.ToString(), initiallyStaged, oldLease,
            syntheticDataOnly = true, separateOwnedOsProcessKilled = killed, challengePointPidMatched = true, ownedBackendExited = true,
            sessionLockHeldAcrossCheckpoint = true, existingRootLeaseExclusivelyHeld = rootLease, otherTenantReadableWhileChildStopped = true,
            rootLeasePresentAfterKill = rootLease, publishedFilesPresentAfterKill = published, freshProviderEvidenceReadVerified = true,
            originalReceiptJournalDecisionTimeFilesAndLeasePreserved = true, preparationSeparatelyRevalidatedAfterKill = preparationRequired,
            separateArchiveCompletionAndNormalRestoreReconciled = true, sourceOtherTenantIdentitySequencesAndKeysUnchanged = true,
            businessTables = evidence.Current.BusinessTables,
            businessRows = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").Sum(t => t.Rows),
            files = package.Report.Files, automaticResumeImplemented = false, tenantActivated = false, webAuthorityAdded = false,
            postgresServerRestartTested = false, realNetworkResponseLossTested = false, powerLossDurabilityAccepted = false,
            crashRecoveryAccepted = false, productionAccepted = false, productionTenTenantCapacityAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static ProcessStartInfo RecoveryPreparationProbeStart()
    {
        var configuration = typeof(TenantRecoveryExportTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var executable = Path.Combine(FindRepo(), "IVA.HotelManagement.Tests.RecoveryProbe", "bin", configuration, "net10.0", "IVA.HotelManagement.Tests.RecoveryProbe.dll");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = FindRepo()
        };
        start.ArgumentList.Add(executable);
        return start;
    }
}
