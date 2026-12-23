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
    [InlineData(TenantRecoveryFinalizationPhase.DecisionRecorded)]
    [InlineData(TenantRecoveryFinalizationPhase.EvidenceArchived)]
    public async Task KillingSeparateFinalizationProcessPreservesCommittedDataAndAuthenticatedEvidence(TenantRecoveryFinalizationPhase point)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await SeedCommittedFinalization(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        await using (var file = new FileStream(Path.Combine(target.Root, "process-probe-package.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await package.WriteToAsync(file);
            file.Flush(true);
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
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root, Point = "Finalization" + point, Token = token
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint" && message.GetProperty("Point").GetString() == "Finalization" + point
                && message.GetProperty("Token").GetString() == token && message.GetProperty("ProcessId").GetInt32() == child.Id,
                "Owned finalization child handshake did not match.");
            var backend = message.GetProperty("BackendPid").GetInt32();
            Assert.False(child.HasExited);
            Assert.Equal(before[2], await target.Digest());
            // Check the PG lock separately from the stale lease: both must stay held after rename.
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
            var evidenceId = point == TenantRecoveryFinalizationPhase.EvidenceArchived
                ? Path.GetFileName(Directory.EnumerateDirectories(target.Work, "resolved-*").Single()) : "restore-" + source.A.ToString("N");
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
        await AssertInterruptedFinalization(source, target, exporter, package, before, journal, point, processKilled: true);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryFinalizationPhase.DecisionRecorded, "RESTORE_FINALIZATION_FAILED")]
    [InlineData(TenantRecoveryFinalizationPhase.EvidenceArchived, "RESTORE_FINALIZATION_ARCHIVED_REVIEW_REQUIRED")]
    public async Task FinalizationCheckpointFailurePreservesEvidenceAndDistinguishesCompletedArchive(TenantRecoveryFinalizationPhase point, string code)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await SeedCommittedFinalization(exporter, package, target);
        var before = await EvidenceDigests(source, target);
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        using var stream = new MemoryStream(); await package.WriteToAsync(stream); stream.Position = 0;
        await Error(code, () => exporter.FinalizeCommittedOfflineCopyAsync(target.Db, stream, target.Uploads, target.Work, true, true,
            new FinalizationAction(phase => { if (phase == point) throw new IOException("synthetic checkpoint"); })));
        await AssertInterruptedFinalization(source, target, exporter, package, before, journal, point, processKilled: false);
        Assert.Null(target.Db.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Closed, target.Db.Database.GetDbConnection().State);
    }

    private sealed class FinalizationAction(Action<TenantRecoveryFinalizationPhase> action) : IProgress<TenantRecoveryFinalizationPhase>
    {
        public void Report(TenantRecoveryFinalizationPhase value) => action(value);
    }

    private static async Task SeedCommittedFinalization(TenantRecoveryExport exporter, TenantRecoveryPackage package, RestoreTarget target)
    {
        // Establish committed data using the existing synthetic lost-response fixture. The actual
        // OS kill below is in the finalizer; it does not claim TCP or PG server failure coverage.
        await using var context = target.Context(target.A, new InterruptCommit(false));
        await Error("RESTORE_RECONCILIATION_REQUIRED", () => RunInterruptedRestore(exporter, package, target, context));
        await File.WriteAllTextAsync(Path.Combine(target.Work, target.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
    }

    private static async Task AssertInterruptedFinalization(Fixture source, RestoreTarget target, TenantRecoveryExport exporter,
        TenantRecoveryPackage package, string[] before, byte[] journal, TenantRecoveryFinalizationPhase point, bool processKilled)
    {
        var complete = point == TenantRecoveryFinalizationPhase.EvidenceArchived;
        var id = complete ? Path.GetFileName(Directory.EnumerateDirectories(target.Work, "resolved-*").Single()) : "restore-" + source.A.ToString("N");
        var operation = Path.Combine(target.Work, id);
        Assert.Equal(journal, await File.ReadAllBytesAsync(Path.Combine(operation, "journal.json")));
        Assert.Equal(2, Directory.EnumerateFiles(operation).Count());
        Assert.Equal("SYNTHETIC-STALE-LEASE", await File.ReadAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock")));
        var after = await EvidenceDigests(source, target);
        for (var i = 0; i < before.Length; i++) if (i != 5) Assert.Equal(before[i], after[i]); // only work evidence changed
        var report = await ReadEvidence(exporter, package, target, id);
        Assert.Equal(TenantRecoveryEvidenceKind.Finalization, report.Kind);
        Assert.Equal(complete ? TenantRecoveryEvidenceState.CompletedArchiveVerified : TenantRecoveryEvidenceState.PendingArchiveVerified, report.State);
        Assert.True(report.ReceiptAuthenticated && report.EvidenceFilesMatch && report.Current.DataMatchesPackage
            && report.Current.PublishedFilesMatch && report.RootLeasePresent && report.ReadOnly && report.RequiresOperatorReview);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(journal)), report.JournalSha256);
        Assert.False(report.AutomaticResumeAllowed || report.ArchivedLeasePresent || report.Current.DataEmpty
            || report.Current.StageExists || report.ProductionAccepted || report.CrashRecoveryAccepted);
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => FinalizeRestore(exporter, package, target));
        await Error(complete ? "RESTORE_JOURNAL_REQUIRED" : "RESTORE_JOURNAL_INCOMPLETE", () => PrepareRetry(exporter, package, target));
        await Error("TARGET_FILES_NOT_EMPTY", () => Restore(exporter, package, target));
        await AssertRetriedContent(source, target, exporter, package); // exact rows/files, reservations and ledger/payment/refund totals
        Assert.Equal(after, await EvidenceDigests(source, target));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-finalization-process"); Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, (processKilled ? "process-" : "failure-") + point + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-finalization-interruption-v1", measuredAtUtc = DateTime.UtcNow, point = point.ToString(),
            syntheticDataOnly = true, separateOwnedOsProcessKilled = processKilled, ownedBackendExited = processKilled,
            gracefulAbortOrExceptionInjectedAtFinalizationCheckpoint = !processKilled,
            sessionAndLeaseLocksHeldThroughCheckpoint = processKilled, authenticatedReceiptAndOriginalJournalPreserved = true,
            state = report.State.ToString(), businessTables = report.Current.BusinessTables, businessRows = 17, files = 2,
            sourceTargetOtherTenantIdentitySequencesUploadsAndKeysUnchanged = true,
            reexportRelationsReservationLedgerPaymentRefundAndFilesReconciled = true,
            readOnlyInspectionAndReplayRejectionsPreservedEvidence = true,
            automaticResumeImplemented = false, tenantActivated = false,
            postgresServerRestartTested = false, realNetworkResponseLossTested = false,
            powerLossDurabilityAccepted = false, crashRecoveryAccepted = false, productionAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
