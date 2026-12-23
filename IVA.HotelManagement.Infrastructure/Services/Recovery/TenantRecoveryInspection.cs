using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public enum TenantRestoreObservedState
{
    ManualReviewRequired,
    CommittedDataAndFilesMatch,
    EmptyDataWithPublishedFiles,
    EmptyDataWithStagedFiles
}

public sealed record TenantRecoveryInspectionReport(TenantRestoreObservedState State, string JournalPhase,
    int BusinessTables, bool DataMatchesPackage, bool DataEmpty, bool PublishedFilesMatch,
    bool StagedFilesMatch, bool DestinationExists, bool StageExists)
{
    // Observing matching bytes is not permission to delete evidence, replay or activate the tenant.
    public bool ReadOnly => true;
    public bool RequiresOperatorReview => true;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Read-only diagnosis of a journal left by an offline rehearsal. Never deletes files/leases,
    /// updates SQL, retries a restore, or treats a journal phase alone as commit evidence.
    /// All writers must remain stopped throughout inspection and any later operator action.
    /// </summary>
    public Task<TenantRecoveryInspectionReport> InspectInterruptedOfflineCopyAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        CancellationToken ct = default) => InspectInterruptedOfflineCopyCoreAsync(target, encryptedPackage,
            uploadsRoot, privateWorkRoot, offlineCopyAcknowledged, null, "RESTORE_INSPECTION_FAILED", ct);

    private async Task<TenantRecoveryInspectionReport> InspectInterruptedOfflineCopyCoreAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        Func<TenantRecoveryInspectionReport, InspectedOperation, Task>? verifiedAction, string failureCode, CancellationToken ct,
        EvidenceSelection? evidence = null)
    {
        try
        {
            Require(evidence == null || verifiedAction == null || evidence.CompletePendingFinalization
                || evidence.CompletePendingRetryArchive || evidence.PreparePendingRetryArchive,
                "RESTORE_EVIDENCE_READ_ONLY_REQUIRED");
            Guard(target, offlineCopyAcknowledged);
            var snapshot = await OpenSnapshot(encryptedPackage, target.CurrentTenantId, ct);
            var tenant = snapshot.TenantId;
            var database = new NpgsqlConnectionStringBuilder(target.Database.GetConnectionString()).Database;
            Require(snapshot.SourceDatabase != null && DatabaseName().IsMatch(snapshot.SourceDatabase), "SOURCE_DATABASE_REQUIRED");
            Require(snapshot.SourceDatabase != database, "SOURCE_AND_TARGET_MUST_DIFFER");
            var uploads = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploadsRoot));
            var work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateWorkRoot));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Require(!Within(work, uploads, comparison) && !Within(uploads, work, comparison), "STAGING_MUST_BE_PRIVATE");
            var operationId = "restore-" + tenant.ToString("N");
            if (evidence != null) ValidateEvidenceId(evidence.Id, tenant);
            var operation = Path.Combine(work, evidence?.Id ?? operationId);
            var destination = Path.Combine(uploads, "tenants", tenant.ToString("N"));
            var stage = Path.Combine(operation, "files");
            CheckAncestors(destination);
            CheckAncestors(stage);
            var leasePath = Path.Combine(work, tenant.ToString("N") + ".lock");
            FileStream? lease = null;
            try
            {
                Require(!Directory.Exists(leasePath), "RESTORE_LEASE_INVALID");
                // Open an existing stale lease without creating/deleting it. An active restore holds
                // FileShare.None; a missing lease is safe because the existing journal blocks replay.
                if (File.Exists(leasePath))
                {
                    Require(!File.GetAttributes(leasePath).HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
                    try { lease = new FileStream(leasePath, FileMode.Open, FileAccess.Read, FileShare.None); }
                    catch (IOException) { throw new TenantRecoveryException("RESTORE_BUSY_OR_INTERRUPTED"); }
                }
                Require(Directory.Exists(operation), "RESTORE_JOURNAL_REQUIRED");
                if (evidence == null)
                    Require(Directory.EnumerateFileSystemEntries(operation).All(p =>
                        Path.GetFileName(p) is "journal.json" or "files"), "RESTORE_JOURNAL_INCOMPLETE");
                var (journal, journalBytes) = await ReadJournal(operation, tenant, ct);
                Require(journal.Database == database && journal.SnapshotSha256 == Hash(JsonSerializer.Serialize(snapshot))
                    && journal.UploadsSha256 == Hash(uploads) && journal.WorkSha256 == Hash(work), "RESTORE_JOURNAL_MISMATCH");

                // Acquire before opening the repeatable-read snapshot: a lock SELECT inside that
                // transaction could otherwise snapshot data just before another restore commits.
                await using var inspectionLock = await AcquireInspectionLock(target, tenant, ct);
                if (evidence != null)
                    evidence.Metadata = await ReadEvidence(operation, evidence.Id, operationId, journal, journalBytes,
                        File.Exists(leasePath), work, ct);
                await using var transaction = await target.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
                var connection = target.Database.GetDbConnection();
                var tx = transaction.GetDbTransaction();
                await Execute(connection, tx, "SET TRANSACTION READ ONLY; SET LOCAL TIME ZONE 'UTC'; SET LOCAL statement_timeout='30s'", tenant, ct);
                var schema = await ReadSchema(connection, tx, tenant, ct);
                Require(schema.SequenceEqual(snapshot.Schema, StringComparer.Ordinal), "TARGET_SCHEMA_MISMATCH");
                var scoped = target.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null).ToArray();
                Require(scoped.All(t => (t.GetSchema() ?? "public") == "public") && scoped.Select(t => t.GetTableName()!)
                    .Append("Tenants").Order(StringComparer.Ordinal).SequenceEqual(snapshot.Tables.Select(t => t.Name).Order(StringComparer.Ordinal)),
                    "TENANT_TABLE_COVERAGE_MISMATCH");
                await VerifyRestoreDependencies(target, connection, tx, snapshot, ct);
                var catalog = await Rows(connection, tx, "SELECT row_to_json(t)::text FROM public.\"Tenants\" t WHERE t.\"Id\"=@tenant", tenant, ct);
                Require(catalog.Count == 1, "TARGET_TENANT_REQUIRED");
                using (var actual = JsonDocument.Parse(catalog[0]))
                using (var original = JsonDocument.Parse(snapshot.Tables.Single(t => t.Name == "Tenants").Rows.Single()))
                {
                    var row = actual.RootElement;
                    Require(!row.GetProperty("IsActive").GetBoolean() && !row.GetProperty("ChannexWebhookEnabled").GetBoolean()
                        && row.GetProperty("AllowedModulesJson").GetString() == "[]"
                        && new[] { "ChannexWebhookExternalId", "ChannexWebhookPropertyId", "ChannexWebhookCallbackUrl" }
                            .All(p => row.GetProperty(p).ValueKind == JsonValueKind.Null), "TARGET_NOT_QUARANTINED");
                    Require(new[] { "Slug", "Name", "TimeZoneId" }.All(p => row.GetProperty(p).GetString() == original.RootElement.GetProperty(p).GetString()),
                        "TARGET_CATALOG_MISMATCH");
                }
                foreach (var table in new[] { "TenantDomains", "TenantMemberships" })
                    Require((await Rows(connection, tx, $"SELECT row_to_json(t)::text FROM public.{Q(table)} t WHERE t.\"TenantId\"=@tenant", tenant, ct)).Count == 0,
                        "TARGET_NOT_QUARANTINED");
                var business = scoped.Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType)).Select(t => t.GetTableName()!).Order(StringComparer.Ordinal).ToArray();
                Require(scoped.Where(t => !typeof(ITenantOwned).IsAssignableFrom(t.ClrType))
                    .All(t => t.ClrType == typeof(TenantDomain) || t.ClrType == typeof(TenantMembership)), "TENANT_TABLE_COVERAGE_MISMATCH");
                var dataMatches = true;
                var dataEmpty = true;
                foreach (var table in business)
                {
                    // RLS could disguise nonempty/mismatched data as an empty or exact snapshot.
                    var unsafeFeatures = await Rows(connection, tx, """
                        SELECT 'unsafe' FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                        WHERE n.nspname='public' AND c.relname=@table AND
                        (c.relrowsecurity OR EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=c.oid AND NOT t.tgisinternal)
                         OR EXISTS(SELECT 1 FROM pg_rewrite r WHERE r.ev_class=c.oid)
                         OR EXISTS(SELECT 1 FROM pg_constraint k WHERE k.conrelid=c.oid AND NOT k.convalidated))
                        """, tenant, ct, new Dictionary<string, object> { ["table"] = table });
                    Require(unsafeFeatures.Count == 0, "TARGET_CUSTOM_BEHAVIOR_UNSUPPORTED");
                    var rows = await Rows(connection, tx, $"SELECT row_to_json(t)::text FROM public.{Q(table)} t WHERE t.\"TenantId\"=@tenant", tenant, ct);
                    dataMatches &= rows.SequenceEqual(snapshot.Tables.Single(t => t.Name == table).Rows, StringComparer.Ordinal);
                    dataEmpty &= rows.Count == 0;
                }
                var destinationExists = Directory.Exists(destination);
                var stageExists = Directory.Exists(stage);
                Require(!File.Exists(destination) && !File.Exists(stage), "FILE_PATH_INVALID");
                var published = await ReadFiles(destination, ct);
                var staged = await ReadFiles(stage, ct);
                bool EqualFiles(List<StoredFile> files) => files.Select(f => (f.Path, f.Sha256))
                    .SequenceEqual(snapshot.Files.Select(f => (f.Path, f.Sha256)));
                var publishedMatches = destinationExists && EqualFiles(published);
                var stagedMatches = stageExists && EqualFiles(staged);
                var state = TenantRestoreObservedState.ManualReviewRequired;
                // An empty business snapshot cannot distinguish commit from rollback; stay conservative.
                if (snapshot.Tables.Where(t => business.Contains(t.Name)).Any(t => t.Rows.Count > 0))
                {
                    if (dataMatches && publishedMatches && !stageExists && journal.Phase is "commit-intent" or "committed")
                        state = TenantRestoreObservedState.CommittedDataAndFilesMatch;
                    else if (dataEmpty && publishedMatches && !stageExists && journal.Phase != "committed")
                        state = TenantRestoreObservedState.EmptyDataWithPublishedFiles;
                    else if (dataEmpty && stagedMatches && !destinationExists && journal.Phase is "staging" or "publishing")
                        state = TenantRestoreObservedState.EmptyDataWithStagedFiles;
                }
                // READ ONLY transaction: no commit marker, sequence or application row is written.
                await transaction.RollbackAsync(ct);
                var report = new TenantRecoveryInspectionReport(state, journal.Phase, business.Length, dataMatches, dataEmpty, publishedMatches,
                    stagedMatches, destinationExists, stageExists);
                // A resolution must re-read all evidence, never accept an earlier inspection report.
                // Keep the session advisory lock and any existing lease until its action completes.
                if (verifiedAction != null) await verifiedAction(report, new(operation, journal, () =>
                {
                    if (lease == null) return;
                    // The resolution receipt must already block replay. Keep the PG session lock
                    // while closing the read handle and moving this marker without deleting it.
                    lease.Dispose();
                    lease = null;
                    File.Move(leasePath, Path.Combine(operation, "previous-lease"));
                }));
                return report;
            }
            finally { if (lease != null) await lease.DisposeAsync(); }
        }
        catch (OperationCanceledException) { throw; }
        catch (TenantRecoveryException) { throw; }
        catch { throw new TenantRecoveryException(failureCode); }
    }

    private sealed record InspectedOperation(string Path, RestoreJournal Journal, Action ArchiveLease);
    private IDataProtector JournalProtector(Guid tenant) => protection.CreateProtector("IVA.TenantRecovery.OfflineJournal.v2", tenant.ToString("N"));
    private sealed record RestoreJournal(int Version, Guid TenantId, string Database, string SnapshotSha256,
        string UploadsSha256, string WorkSha256, string Phase);

    private static async Task<InspectionLock> AcquireInspectionLock(ApplicationDbContext target, Guid tenant, CancellationToken ct)
    {
        var key = BitConverter.ToInt64(SHA256.HashData(tenant.ToByteArray()), 0);
        await target.Database.OpenConnectionAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", (NpgsqlConnection)target.Database.GetDbConnection());
            command.Parameters.AddWithValue("key", key);
            // Do not cancel a session-lock response after PG has acquired it. This nonblocking
            // query has the provider's bounded command timeout; cancellation resumes at BeginTransaction.
            Require(Equals(true, await command.ExecuteScalarAsync(CancellationToken.None)), "RESTORE_BUSY_OR_INTERRUPTED");
            return new(target, key);
        }
        catch { await target.Database.CloseConnectionAsync(); throw; }
    }

    private sealed class InspectionLock(ApplicationDbContext target, long key) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", (NpgsqlConnection)target.Database.GetDbConnection());
                command.Parameters.AddWithValue("key", key);
                Require(Equals(true, await command.ExecuteScalarAsync(CancellationToken.None)), "RESTORE_INSPECTION_FAILED");
            }
            finally { await target.Database.CloseConnectionAsync(); }
        }
    }

    private async Task<(RestoreJournal Journal, byte[] Bytes)> ReadJournal(string operation, Guid tenant, CancellationToken ct)
    {
        var path = Path.Combine(operation, "journal.json");
        var bytes = await ReadRecoveryMetadata(path, "RESTORE_JOURNAL_INVALID", ct);
        using var document = JsonDocument.Parse(bytes);
        var envelope = document.RootElement;
        Require(envelope.GetProperty("Version").GetInt32() == 2, "RESTORE_JOURNAL_VERSION_UNSUPPORTED");
        RestoreJournal? journal;
        try { journal = JsonSerializer.Deserialize<RestoreJournal>(JournalProtector(tenant).Unprotect(envelope.GetProperty("Protected").GetBytesFromBase64())); }
        catch { throw new TenantRecoveryException("RESTORE_JOURNAL_INVALID"); }
        Require(journal != null && journal.Version == 2 && journal.TenantId == tenant
            && journal.Phase is "staging" or "publishing" or "commit-intent" or "committed", "RESTORE_JOURNAL_INVALID");
        return (journal, bytes);
    }

    private static async Task<byte[]> ReadRecoveryMetadata(string path, string code, CancellationToken ct)
    {
        Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), code);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Require(stream.Length is > 0 and <= 16384, code);
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        Require(stream.Length == bytes.Length, code);
        return bytes;
    }

    private static async Task VerifyRestoreDependencies(ApplicationDbContext target, DbConnection connection,
        DbTransaction tx, Snapshot snapshot, CancellationToken ct)
    {
        foreach (var dependency in snapshot.Dependencies)
        {
            var principal = target.Model.GetEntityTypes().SingleOrDefault(t => t.GetTableName() == dependency.Table
                && t.FindProperty("TenantId") == null && t.ClrType != typeof(Tenant));
            Require(principal != null && (principal.GetSchema() ?? "public") == "public", "GLOBAL_DEPENDENCY_MISMATCH");
            var store = StoreObjectIdentifier.Table(dependency.Table, principal.GetSchema());
            using var key = JsonDocument.Parse(dependency.Key);
            var keyNames = principal.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName(store)!).ToArray();
            Require(key.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)
                .SequenceEqual(keyNames.Order(StringComparer.Ordinal)), "GLOBAL_DEPENDENCY_MISMATCH");
            var sqlTable = "public." + Q(dependency.Table);
            var where = string.Join(" AND ", keyNames.Select(p => $"p.{Q(p)}=k.{Q(p)}"));
            var matches = await Rows(connection, tx,
                $"SELECT row_to_json(p)::text FROM {sqlTable} p CROSS JOIN jsonb_populate_record(NULL::{sqlTable},@key::jsonb) k WHERE {where}", snapshot.TenantId, ct,
                new Dictionary<string, object> { ["key"] = dependency.Key });
            Require(matches.Count == 1 && Hash(matches[0]) == dependency.RowSha256, "GLOBAL_DEPENDENCY_MISMATCH");
        }
    }
}
