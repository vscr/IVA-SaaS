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
    [InlineData(TenantRecoveryCompletionPhase.EvidenceVerified)]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceArchived)]
    public async Task PendingFinalizationCompletionProcessKillPreservesOriginalDecisionAndCommittedData(TenantRecoveryCompletionPhase point)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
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
        var killed = false;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root,
                Point = "Completion" + point, Token = token, reviewed.ReceiptSha256, reviewed.JournalSha256
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint" && message.GetProperty("Point").GetString() == "Completion" + point
                && message.GetProperty("Token").GetString() == token && message.GetProperty("ProcessId").GetInt32() == child.Id,
                "Owned completion child handshake did not match.");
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
            Assert.Throws<IOException>(() =>
            {
                using var lease = new FileStream(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), FileMode.Open, FileAccess.Read, FileShare.None);
            });
            var evidenceId = point == TenantRecoveryCompletionPhase.EvidenceArchived ? reviewed.ArchiveId : "restore-" + source.A.ToString("N");
            await Error("RESTORE_BUSY_OR_INTERRUPTED", () => ReadEvidence(exporter, package, target, evidenceId));
            child.Kill(); killed = true;
            await child.WaitForExitAsync(ct);
            Assert.NotEqual(0, child.ExitCode);
            Assert.True((await child.StandardError.ReadToEndAsync(ct)).Length == 0, "Child diagnostics were suppressed.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await WaitForOwnedBackendExit(target, backend, ct);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Assert.True(killed);
        await AssertCompletionInterruption(source, target, exporter, package, reviewed, before, original, point, "process");
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceVerified, "RESTORE_COMPLETION_FAILED")]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceArchived, "RESTORE_COMPLETION_ARCHIVED_REVIEW_REQUIRED")]
    public async Task PendingFinalizationCompletionProcessObserverFailureDistinguishesRenameOutcome(TenantRecoveryCompletionPhase point, string code)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        await Error(code, () => CompleteObserved(exporter, package, target, reviewed,
            new CompletionAction(phase => { if (phase == point) throw new IOException("synthetic checkpoint"); })));
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
        await AssertCompletionInterruption(source, target, exporter, package, reviewed, before, original, point, "failure");
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceVerified)]
    [InlineData(TenantRecoveryCompletionPhase.EvidenceArchived)]
    public async Task PendingFinalizationCompletionProcessCancellationHonorsRenameBoundary(TenantRecoveryCompletionPhase point)
    {
        await using var source = await CreateFixture(); await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var reviewed = await PendingCompletion(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        var original = FilesDigest(Path.GetDirectoryName(JournalPath(target))!);
        using var cancelled = new CancellationTokenSource();
        var progress = new CompletionAction(phase => { if (phase == point) cancelled.Cancel(); });
        if (point == TenantRecoveryCompletionPhase.EvidenceVerified)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CompleteObserved(exporter, package, target, reviewed, progress, cancelled.Token));
        else
            Assert.Equal(reviewed.ArchiveId, (await CompleteObserved(exporter, package, target, reviewed, progress, cancelled.Token)).ArchiveId);
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
        await AssertCompletionInterruption(source, target, exporter, package, reviewed, before, original, point, "cancellation");
    }

    private sealed class CompletionAction(Action<TenantRecoveryCompletionPhase> action) : IProgress<TenantRecoveryCompletionPhase>
    {
        public void Report(TenantRecoveryCompletionPhase value) => action(value);
    }

    private static async Task<TenantRecoveryCompletionReport> CompleteObserved(TenantRecoveryExport exporter,
        TenantRecoveryPackage package, RestoreTarget target, TenantRecoveryEvidenceReport reviewed,
        IProgress<TenantRecoveryCompletionPhase> progress, CancellationToken ct = default)
    {
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        return await exporter.CompletePendingFinalizationAsync(target.Db, stream, target.Uploads, target.Work,
            reviewed.ReceiptSha256, reviewed.JournalSha256, true, true, progress, ct);
    }

    private static async Task AssertCompletionInterruption(Fixture source, RestoreTarget target, TenantRecoveryExport exporter,
        TenantRecoveryPackage package, TenantRecoveryEvidenceReport reviewed, string[] before, string original,
        TenantRecoveryCompletionPhase point, string scenario)
    {
        var complete = point == TenantRecoveryCompletionPhase.EvidenceArchived;
        var id = complete ? reviewed.ArchiveId : "restore-" + source.A.ToString("N");
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, id)));
        Assert.Equal(2, Directory.EnumerateFiles(Path.Combine(target.Work, id)).Count());
        Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock")));
        Assert.Equal(complete, !Directory.Exists(Path.Combine(target.Work, "restore-" + source.A.ToString("N"))));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (!complete || i != 5) Assert.Equal(before[i], after[i]);
        var evidence = await ReadEvidence(exporter, package, target, id);
        Assert.Equal(complete ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, evidence.State);
        Assert.Equal(reviewed.RecordedAtUtc, evidence.RecordedAtUtc);
        Assert.Equal(reviewed.ReceiptSha256, evidence.ReceiptSha256); Assert.Equal(reviewed.JournalSha256, evidence.JournalSha256);
        Assert.True(evidence.ReceiptAuthenticated && evidence.EvidenceFilesMatch && evidence.RootLeasePresent
            && evidence.Current.DataMatchesPackage && evidence.Current.PublishedFilesMatch && evidence.ReadOnly && evidence.RequiresOperatorReview);
        Assert.False(evidence.AutomaticResumeAllowed || evidence.CrashRecoveryAccepted || evidence.ProductionAccepted);
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => FinalizeRestore(exporter, package, target));
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        await AssertRetriedContent(source, target, exporter, package);
        Assert.Equal(after, await EvidenceDigests(source, target));
        // Before-rename interruption leaves the original reviewed evidence, not automatic permission.
        // A separate explicit completion must re-read the full SQL/files/receipt under the locks.
        if (!complete) Assert.Equal(reviewed.ArchiveId, (await CompletePending(exporter, package, target, reviewed)).ArchiveId);
        await Error("RESTORE_JOURNAL_REQUIRED", () => CompletePending(exporter, package, target, reviewed));
        var archived = await ReadEvidence(exporter, package, target, reviewed.ArchiveId);
        Assert.Equal(TenantRecoveryEvidenceState.CompletedArchiveVerified, archived.State);
        Assert.Equal(original, FilesDigest(Path.Combine(target.Work, reviewed.ArchiveId)));
        Assert.Equal(reviewed.RecordedAtUtc, archived.RecordedAtUtc);
        var final = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], final[i]);
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-completion-process"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, scenario + "-" + point + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-completion-interruption-v1", measuredAtUtc = DateTime.UtcNow, scenario, point = point.ToString(),
            syntheticDataOnly = true, separateOwnedOsProcessKilled = scenario == "process", ownedBackendExited = scenario == "process",
            sessionAndLeaseLocksHeldThroughCheckpoint = scenario == "process", originalDecisionJournalReceiptLeaseAndTimePreserved = true,
            stateAfterInterruption = evidence.State.ToString(), separateExplicitCompletionAfterReview = !complete,
            businessTables = evidence.Current.BusinessTables, businessRows = 17, files = 2,
            sourceTargetOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            reexportRelationsReservationLedgerPaymentRefundAndFilesReconciled = true,
            readOnlyInspectionAndReplayRejectionsPreservedEvidence = true,
            automaticResumeImplemented = false, tenantActivated = false, postgresServerRestartTested = false,
            realNetworkResponseLossTested = false, powerLossDurabilityAccepted = false, crashRecoveryAccepted = false, productionAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
