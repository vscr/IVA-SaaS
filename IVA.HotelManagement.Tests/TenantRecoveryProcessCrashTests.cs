using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("DataVerified")]
    [InlineData("FilesStaged")]
    [InlineData("FilesPublished")]
    [InlineData("BeforeCommit")]
    [InlineData("AfterCommit")]
    public async Task KillingSeparateRestoreProcessPreservesEvidenceAndOtherTenantAtFiveRealCheckpoints(string point)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        await using (var file = new FileStream(Path.Combine(target.Root, "process-probe-package.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await package.WriteToAsync(file);
            file.Flush(true);
        }
        var sourceBefore = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var protectedBefore = await target.Digest(excludeRestoredBusiness: true);
        var targetBefore = await target.Digest();
        var sequences = await target.SequenceDigest();
        var otherFiles = FilesDigest(target.Uploads);
        var allKeys = FilesDigest(Path.Combine(target.Root, "keys"));
        var business = package.Report.Tables.Where(t => t.Table is not "Tenants" and not "TenantDomains" and not "TenantMemberships").ToArray();
        var token = Guid.NewGuid().ToString("N");
        var configuration = typeof(TenantRecoveryExportTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        var executable = Path.Combine(FindRepo(), "IVA.HotelManagement.Tests.RecoveryProbe", "bin", configuration,
            "net10.0", "IVA.HotelManagement.Tests.RecoveryProbe.dll");
        Assert.True(File.Exists(executable), "Build the test-only RecoveryProbe project before running process crash acceptance.");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = FindRepo()
        };
        start.ArgumentList.Add(executable); // credentials/package/private paths are never command-line arguments
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        var killed = false;
        var backendGone = false;
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root, Point = point, Token = token
            }).AsMemory(), ct);
            child.StandardInput.Close();
            var readyText = await ReadProbeLine(child.StandardOutput, ct);
            using var ready = JsonDocument.Parse(readyText);
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint"
                && message.GetProperty("Point").GetString() == point && message.GetProperty("Token").GetString() == token
                && message.GetProperty("ProcessId").GetInt32() == child.Id, "Owned child checkpoint handshake did not match.");
            var backend = message.GetProperty("BackendPid").GetInt32();
            Assert.False(child.HasExited);
            // Observe from a separate connection while the child is still alive. No abort handler has run.
            Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));
            await using (var other = target.Context(target.B))
            {
                Assert.Equal(1, await other.Rooms.CountAsync(ct));
                Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount, ct));
            }
            Assert.Equal(point == "AfterCommit" ? 1 : 0, await target.Db.Reservations.CountAsync(ct));
            child.Kill(); // this exact owned process handle only; no graceful cancellation/exception injection
            killed = true;
            await child.WaitForExitAsync(ct);
            Assert.NotEqual(0, child.ExitCode);
            var diagnostics = await child.StandardError.ReadToEndAsync(ct);
            Assert.True(diagnostics.Length == 0, "Child diagnostics were suppressed from acceptance output.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await WaitForOwnedBackendExit(target, backend, ct);
            backendGone = true;
        }
        finally
        {
            if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
        }
        Assert.True(killed && backendGone);
        Assert.Equal(sourceBefore, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(otherFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(allKeys, FilesDigest(Path.Combine(target.Root, "keys")));
        var lease = Path.Combine(target.Work, source.A.ToString("N") + ".lock");
        // Unix implements DeleteOnClose in managed disposal, which SIGKILL cannot run.
        // Preserve that stale file; do not simulate Windows cleanup or remove evidence here.
        var staleLeaseRemains = !OperatingSystem.IsWindows();
        Assert.Equal(staleLeaseRemains, File.Exists(lease));
        if (staleLeaseRemains)
        {
            using var released = new FileStream(lease, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Equal(0, released.Length); // the OS released the exact killed child's file lock
        }
        TenantRecoveryInspectionReport? inspection = null;
        if (point == "DataVerified")
        {
            Assert.Equal(targetBefore, await target.Digest());
            Assert.False(Directory.Exists(target.TenantFiles));
            if (staleLeaseRemains)
                Assert.Equal(new[] { lease }, Directory.EnumerateFileSystemEntries(target.Work).ToArray());
            else
                Assert.Empty(Directory.EnumerateFileSystemEntries(target.Work));
            var workBeforeRetry = FilesDigest(target.Work);
            await Error("RESTORE_JOURNAL_REQUIRED", () => Inspect(exporter, package, target));
            if (staleLeaseRemains)
            {
                // No journal exists for the existing reconciliation APIs. Linux must stay blocked;
                // a separate operator procedure is still required, not invented by this test.
                await Error("RESTORE_BUSY_OR_INTERRUPTED", () => Restore(exporter, package, target));
                Assert.Equal(targetBefore, await target.Digest());
                Assert.False(Directory.Exists(target.TenantFiles));
                Assert.Equal(workBeforeRetry, FilesDigest(target.Work));
            }
            else
            {
                // Windows removed the lease; no published/staged files or journal blocks retry.
                Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
            }
        }
        else
        {
            var uploadsBeforeInspection = FilesDigest(target.Uploads);
            var workBeforeInspection = FilesDigest(target.Work);
            var databaseBeforeInspection = await target.Digest();
            inspection = await Inspect(exporter, package, target);
            Assert.True(inspection.ReadOnly && inspection.RequiresOperatorReview);
            Assert.False(inspection.CrashRecoveryAccepted || inspection.ProductionAccepted);
            Assert.Equal(57, inspection.BusinessTables);
            Assert.Equal(point switch
            {
                "FilesStaged" => TenantRestoreObservedState.EmptyDataWithStagedFiles,
                "AfterCommit" => TenantRestoreObservedState.CommittedDataAndFilesMatch,
                _ => TenantRestoreObservedState.EmptyDataWithPublishedFiles
            }, inspection.State);
            Assert.Equal(point switch { "FilesStaged" => "staging", "FilesPublished" => "publishing", _ => "commit-intent" }, inspection.JournalPhase);
            if (point != "AfterCommit") Assert.Equal(targetBefore, databaseBeforeInspection);
            var retryError = point == "FilesStaged"
                ? (staleLeaseRemains ? "RESTORE_BUSY_OR_INTERRUPTED" : "RESTORE_RECONCILIATION_REQUIRED")
                : "TARGET_FILES_NOT_EMPTY";
            await Error(retryError, () => Restore(exporter, package, target));
            Assert.Equal(databaseBeforeInspection, await target.Digest());
            Assert.Equal(uploadsBeforeInspection, FilesDigest(target.Uploads));
            Assert.Equal(workBeforeInspection, FilesDigest(target.Work));
        }
        if (point == "AfterCommit" || (point == "DataVerified" && !staleLeaseRemains))
        {
            var actual = await exporter.CaptureOfflineCopyAsync(target.Db, target.Uploads, true);
            foreach (var table in business) Assert.Equal(table, actual.Report.Tables.Single(t => t.Table == table.Table));
            Assert.Equal(package.Report.FilesSha256, actual.Report.FilesSha256);
            Assert.Equal(package.Report.LedgerTotalTry, actual.Report.LedgerTotalTry);
            Assert.Equal(package.Report.ReservationTotals, actual.Report.ReservationTotals);
            Assert.Equal(package.Report.PaymentAmounts, actual.Report.PaymentAmounts);
            Assert.Equal(package.Report.RefundAmounts, actual.Report.RefundAmounts);
            var reservation = await target.Db.Reservations.AsNoTracking().SingleAsync();
            Assert.Equal("SYNTHETIC-IDENTITY", new TenantSensitiveDataProtector(target.Db, target.Provider)
                .Unprotect("passport", reservation.PassportNumber!));
        }
        Assert.Equal(protectedBefore, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(otherFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(allKeys, FilesDigest(Path.Combine(target.Root, "keys")));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-process-crash");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, point + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-process-crash-acceptance-v1", measuredAtUtc = DateTime.UtcNow, point,
            syntheticDataOnly = true, separateOwnedOsProcessKilled = killed, ownedBackendExited = backendGone,
            gracefulAbortOrExceptionInjected = false, sourceAndOtherTenantUnchanged = true,
            identitySequencesAndKeyringUnchanged = true, businessTables = business.Length,
            sourceBusinessRows = business.Sum(t => t.Rows), sourceFiles = package.Report.Files,
            observedState = inspection?.State.ToString() ?? "NoJournalBeforeStaging",
            inspection, cleanRetryBeforeJournalOnly = point == "DataVerified" && !staleLeaseRemains,
            staleLeasePreservedAfterKill = staleLeaseRemains,
            preJournalRetryBlocked = point == "DataVerified" && staleLeaseRemains,
            preJournalStaleLeaseAutomaticRemoval = false,
            inspectionChangedDatabaseOrFiles = false, automaticFinalizeCleanupOrReplay = false,
            realPostgreSqlServerRestartTested = false, realNetworkResponseLossTested = false,
            powerLossDurabilityAccepted = false, crashRecoveryAccepted = false,
            productionAccepted = false, productionTenTenantCapacityAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static async Task<string> ReadProbeLine(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), ct) != 0)
        {
            if (buffer[0] == '\n') return text.ToString();
            Assert.True(text.Length < 2048, "Probe handshake exceeded its bounded size; contents suppressed.");
            text.Append(buffer[0]);
        }
        throw new InvalidOperationException("Probe exited before its private checkpoint handshake.");
    }

    private static async Task WaitForOwnedBackendExit(RestoreTarget target, int pid, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(target.ConnectionString);
        await connection.OpenAsync(ct);
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            await using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE datname=current_database() AND pid=@pid", connection);
            command.Parameters.AddWithValue("pid", pid);
            if (Equals(0L, await command.ExecuteScalarAsync(ct))) return;
            await Task.Delay(100, ct);
        }
        throw new InvalidOperationException("Owned probe backend did not exit within the isolated acceptance bound.");
    }
}
