using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Recovery;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantRecoveryExportTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(TenantRecoveryRetryPhase.DecisionRecorded)]
    [InlineData(TenantRecoveryRetryPhase.FilesQuarantined)]
    [InlineData(TenantRecoveryRetryPhase.LeaseArchived)]
    [InlineData(TenantRecoveryRetryPhase.EvidenceArchived)]
    public async Task KillingSeparateRetryProcessPreservesFilesJournalLeaseAndReplayBoundary(TenantRecoveryRetryPhase point)
    {
        await using var source = await CreateFixture();
        await RichSource(source);
        await using var target = await RestoreTarget.Create(source);
        var exporter = new TenantRecoveryExport(source.Provider);
        var package = await exporter.CaptureOfflineCopyAsync(source.Db, source.Uploads, true);
        var sourceData = await source.DatabaseDigest();
        var sourceFiles = FilesDigest(source.Uploads);
        var before = await target.Digest();
        var sequences = await target.SequenceDigest();
        var otherFiles = FilesDigest(target.Uploads);
        var keys = FilesDigest(Path.Combine(target.Root, "keys"));
        await InterruptForRetry(exporter, package, target, false);
        await File.WriteAllTextAsync(Path.Combine(target.Work, source.A.ToString("N") + ".lock"), "SYNTHETIC-STALE-LEASE");
        var journal = await File.ReadAllBytesAsync(JournalPath(target));
        await using (var file = new FileStream(Path.Combine(target.Root, "process-probe-package.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await package.WriteToAsync(file);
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
                Version = 1, target.ConnectionString, TenantId = source.A, target.Root, Point = "Retry" + point, Token = token
            }).AsMemory(), ct);
            child.StandardInput.Close();
            using var ready = JsonDocument.Parse(await ReadProbeLine(child.StandardOutput, ct));
            var message = ready.RootElement;
            Assert.True(message.GetProperty("Event").GetString() == "Checkpoint" && message.GetProperty("Point").GetString() == "Retry" + point
                && message.GetProperty("Token").GetString() == token && message.GetProperty("ProcessId").GetInt32() == child.Id,
                "Owned retry child handshake did not match.");
            var backend = message.GetProperty("BackendPid").GetInt32();
            Assert.False(child.HasExited);
            Assert.Equal(before, await target.Digest());
            await using (var other = target.Context(target.B))
            {
                Assert.Equal(1, await other.Rooms.CountAsync(ct));
                Assert.Equal(50m, await other.PaymentEntries.SumAsync(e => e.Amount, ct));
            }
            // The operation has moved, but the preparer must still hold the PG session lock.
            if (point == TenantRecoveryRetryPhase.EvidenceArchived)
                await Error("RESTORE_BUSY_OR_INTERRUPTED", () => Restore(exporter, package, target));
            child.Kill(); killed = true;
            await child.WaitForExitAsync(ct);
            Assert.NotEqual(0, child.ExitCode);
            Assert.True((await child.StandardError.ReadToEndAsync(ct)).Length == 0, "Child diagnostics were suppressed.");
            Assert.True((await child.StandardOutput.ReadToEndAsync(ct)).Length == 0, "Unexpected child output was suppressed.");
            await WaitForOwnedBackendExit(target, backend, ct);
        }
        finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        Assert.True(killed);
        Assert.Equal(before, await target.Digest());
        await AssertInterruptedRetryEvidence(source, target, journal, point);
        var complete = point == TenantRecoveryRetryPhase.EvidenceArchived;
        if (complete)
        {
            var archive = Directory.EnumerateDirectories(target.Work, "retry-*").Single();
            var evidence = FilesDigest(archive);
            Assert.True((await Restore(exporter, package, target)).OfflineRestoreVerified);
            await AssertRetriedContent(source, target, exporter, package);
            Assert.Equal(evidence, FilesDigest(archive));
        }
        Assert.Equal(before, await target.Digest(excludeRestoredBusiness: true));
        Assert.Equal(sequences, await target.SequenceDigest());
        Assert.Equal(otherFiles, FilesDigest(target.Uploads, target.TenantFiles));
        Assert.Equal(keys, FilesDigest(Path.Combine(target.Root, "keys")));
        Assert.Equal(sourceData, await source.DatabaseDigest());
        Assert.Equal(sourceFiles, FilesDigest(source.Uploads));
        var folder = Path.Combine(FindRepo(), "tmp", "saas-readiness", "tenant-retry");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "process-" + point + ".json"), JsonSerializer.Serialize(new
        {
            format = "iva-tenant-retry-process-crash-v1", measuredAtUtc = DateTime.UtcNow, point = point.ToString(),
            syntheticDataOnly = true, separateOwnedOsProcessKilled = killed, ownedBackendExited = true,
            gracefulAbortOrExceptionInjectedAtRetryCheckpoint = false, evidencePreserved = true,
            partialArchiveReplayRejected = !complete, completedArchiveNormalRetryVerified = complete,
            sessionLockHeldThroughFinalRename = complete,
            sourceOtherTenantIdentitySequencesAndKeysUnchanged = true,
            postgresServerRestartTested = false, realNetworkResponseLossTested = false,
            powerLossDurabilityAccepted = false, crashRecoveryAccepted = false, productionAccepted = false
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
