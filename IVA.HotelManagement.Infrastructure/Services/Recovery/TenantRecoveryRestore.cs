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

public enum TenantRecoveryPhase { DataVerified, FilesStaged, FilesPublished }

public sealed record TenantRecoveryRestoreReport(TenantRecoveryReport Source,
    IReadOnlyList<RecoveryTableSummary> RestoredTables, int WithheldCatalogRows, int WithheldDomains,
    int WithheldMemberships, int VerifiedFiles)
{
    public bool OfflineRestoreVerified => true;
    public bool ProductionAccepted => false;
    public bool CrashRecoveryAccepted => false;
}

public sealed partial class TenantRecoveryExport
{
    /// <summary>
    /// Restores into a different, disposable offline database, preserving IDs and all FK enforcement.
    /// Catalog, domains and memberships stay quarantined. No shared Identity or sequence writes.
    /// An interrupted/ambiguous commit leaves a private journal and blocks automatic retries.
    /// </summary>
    public async Task<TenantRecoveryRestoreReport> RestoreOfflineCopyAsync(ApplicationDbContext target,
        Stream encryptedPackage, string uploadsRoot, string privateWorkRoot, bool offlineCopyAcknowledged,
        IProgress<TenantRecoveryPhase>? progress = null, CancellationToken ct = default)
    {
        string? operation = null;
        string? destination = null;
        FileStream? lease = null;
        IDbContextTransaction? transaction = null;
        var published = false;
        var commitAttempted = false;
        try
        {
            Guard(target, offlineCopyAcknowledged);
            var snapshot = await OpenSnapshot(encryptedPackage, target.CurrentTenantId, ct);
            var sourceReport = Report(snapshot);
            var targetDatabase = new NpgsqlConnectionStringBuilder(target.Database.GetConnectionString()).Database;
            Require(snapshot.SourceDatabase != null && DatabaseName().IsMatch(snapshot.SourceDatabase), "SOURCE_DATABASE_REQUIRED");
            Require(snapshot.SourceDatabase != targetDatabase, "SOURCE_AND_TARGET_MUST_DIFFER");
            var uploads = Path.TrimEndingDirectorySeparator(Path.GetFullPath(uploadsRoot));
            var work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(privateWorkRoot));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Require(!Within(work, uploads, comparison) && !Within(uploads, work, comparison), "STAGING_MUST_BE_PRIVATE");
            destination = Path.Combine(uploads, "tenants", snapshot.TenantId.ToString("N"));
            CheckAncestors(destination);
            CheckAncestors(work);
            Require(!Directory.Exists(destination) && !File.Exists(destination), "TARGET_FILES_NOT_EMPTY");
            Directory.CreateDirectory(work);
            var leasePath = Path.Combine(work, snapshot.TenantId.ToString("N") + ".lock");
            try { lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (IOException) { throw new TenantRecoveryException("RESTORE_BUSY_OR_INTERRUPTED"); }
            var operationPath = Path.Combine(work, "restore-" + snapshot.TenantId.ToString("N"));
            Require(!Directory.Exists(operationPath) && !File.Exists(operationPath), "RESTORE_RECONCILIATION_REQUIRED");

            transaction = await target.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var connection = target.Database.GetDbConnection();
            var tx = transaction.GetDbTransaction();
            var tenant = snapshot.TenantId;
            await Execute(connection, tx, "SET LOCAL TIME ZONE 'UTC'; SET LOCAL statement_timeout = '30s'", tenant, ct);
            var lockKey = BitConverter.ToInt64(SHA256.HashData(tenant.ToByteArray()), 0);
            var acquired = await Rows(connection, tx, "SELECT pg_try_advisory_xact_lock(@lock)::text", tenant, ct,
                new Dictionary<string, object> { ["lock"] = lockKey });
            Require(acquired.Single() == "true", "RESTORE_BUSY_OR_INTERRUPTED");
            var catalog = await Rows(connection, tx,
                "SELECT row_to_json(t)::text FROM public.\"Tenants\" t WHERE t.\"Id\"=@tenant FOR UPDATE", tenant, ct);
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
            var schema = await ReadSchema(connection, tx, tenant, ct);
            Require(schema.SequenceEqual(snapshot.Schema, StringComparer.Ordinal), "TARGET_SCHEMA_MISMATCH");
            var scoped = target.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null).ToArray();
            Require(scoped.All(t => (t.GetSchema() ?? "public") == "public"), "SCHEMA_UNSUPPORTED");
            Require(scoped.Select(t => t.GetTableName()!).Append("Tenants").Order(StringComparer.Ordinal)
                .SequenceEqual(snapshot.Tables.Select(t => t.Name).Order(StringComparer.Ordinal)), "TENANT_TABLE_COVERAGE_MISMATCH");
            foreach (var type in scoped)
                Require((await Rows(connection, tx,
                    $"SELECT row_to_json(t)::text FROM public.{Q(type.GetTableName()!)} t WHERE t.\"TenantId\"=@tenant", tenant, ct)).Count == 0,
                    "TARGET_TENANT_NOT_EMPTY");
            var business = scoped.Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType)).ToArray();
            Require(scoped.Except(business).All(t => t.ClrType == typeof(TenantDomain) || t.ClrType == typeof(TenantMembership)), "TENANT_TABLE_COVERAGE_MISMATCH");
            foreach (var type in business)
            {
                var unsafeFeatures = await Rows(connection, tx, """
                    SELECT 'unsafe' FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='public' AND c.relname=@table AND
                    (c.relrowsecurity OR EXISTS(SELECT 1 FROM pg_trigger t WHERE t.tgrelid=c.oid AND NOT t.tgisinternal)
                     OR EXISTS(SELECT 1 FROM pg_rewrite r WHERE r.ev_class=c.oid)
                     OR EXISTS(SELECT 1 FROM pg_constraint k WHERE k.conrelid=c.oid AND NOT k.convalidated))
                    """, tenant, ct, new Dictionary<string, object> { ["table"] = type.GetTableName()! });
                Require(unsafeFeatures.Count == 0, "TARGET_CUSTOM_BEHAVIOR_UNSUPPORTED");
            }
            await VerifyRestoreDependencies(target, connection, tx, snapshot, ct);

            var plans = new List<RestoreTable>();
            foreach (var type in business)
            {
                var name = type.GetTableName()!;
                var store = StoreObjectIdentifier.Table(name, type.GetSchema());
                var columns = await Rows(connection, tx, """
                    SELECT json_build_object('Name',a.attname,'Generated',a.attgenerated::text)::text
                    FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                    WHERE n.nspname='public' AND c.relname=@table AND a.attnum>0 AND NOT a.attisdropped
                    """, tenant, ct, new Dictionary<string, object> { ["table"] = name });
                var nullable = type.GetForeignKeys().SelectMany(f => f.Properties).Where(p => p.IsNullable && p.Name != "TenantId")
                    .Select(p => p.GetColumnName(store)!).ToHashSet(StringComparer.Ordinal);
                var keys = type.FindPrimaryKey()!.Properties.Select(p => p.GetColumnName(store)!).ToArray();
                Require(!keys.Any(nullable.Contains), "NULLABLE_KEY_UNSUPPORTED");
                var plan = new RestoreTable(name, columns.Select(c => JsonSerializer.Deserialize<RestoreColumn>(c)!)
                    .Where(c => c.Generated == "").Select(c => c.Name).ToArray(), keys, nullable,
                    snapshot.Tables.Single(t => t.Name == name).Rows);
                await CheckSequences(connection, tx, tenant, plan, ct);
                plans.Add(plan);
            }
            var remaining = plans.Where(p => p.Rows.Count > 0).ToList();
            var ordered = new List<RestoreTable>();
            while (remaining.Count > 0)
            {
                var next = remaining.OrderBy(p => p.Name, StringComparer.Ordinal).FirstOrDefault(p =>
                    !business.Single(t => t.GetTableName() == p.Name).GetForeignKeys()
                        .Where(f => f.Properties.All(property => !property.IsNullable) && f.PrincipalEntityType.GetTableName() != p.Name)
                        .Any(f => remaining.Any(r => r.Name == f.PrincipalEntityType.GetTableName())));
                Require(next != null, "REQUIRED_FK_CYCLE_UNSUPPORTED");
                ordered.Add(next!);
                remaining.Remove(next!);
            }
            foreach (var plan in ordered)
            {
                var columns = string.Join(',', plan.Columns.Select(Q));
                var values = string.Join(',', plan.Columns.Select(c => plan.NullableForeignKeys.Contains(c) ? "NULL" : "r." + Q(c)));
                await Execute(connection, tx,
                    $"INSERT INTO public.{Q(plan.Name)} ({columns}) OVERRIDING SYSTEM VALUE SELECT {values} FROM jsonb_populate_recordset(NULL::public.{Q(plan.Name)},@rows::jsonb) r", tenant, ct,
                    new Dictionary<string, object> { ["rows"] = "[" + string.Join(',', plan.Rows) + "]" });
            }
            foreach (var plan in ordered.Where(p => p.NullableForeignKeys.Count > 0))
            {
                var assignments = string.Join(',', plan.NullableForeignKeys.Select(c => Q(c) + "=r." + Q(c)));
                var where = string.Join(" AND ", plan.Keys.Select(c => "t." + Q(c) + "=r." + Q(c)));
                await Execute(connection, tx,
                    $"UPDATE public.{Q(plan.Name)} t SET {assignments} FROM jsonb_populate_recordset(NULL::public.{Q(plan.Name)},@rows::jsonb) r WHERE t.\"TenantId\"=@tenant AND {where}", tenant, ct,
                    new Dictionary<string, object> { ["rows"] = "[" + string.Join(',', plan.Rows) + "]" });
            }
            await Execute(connection, tx, "SET CONSTRAINTS ALL IMMEDIATE", tenant, ct);
            var verified = new List<RecoveryTableSummary>();
            foreach (var plan in plans.OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var rows = await Rows(connection, tx,
                    $"SELECT row_to_json(t)::text FROM public.{Q(plan.Name)} t WHERE t.\"TenantId\"=@tenant", tenant, ct);
                Require(rows.SequenceEqual(plan.Rows, StringComparer.Ordinal), "RESTORED_DATA_MISMATCH");
                verified.Add(new(plan.Name, rows.Count, Hash(JsonSerializer.Serialize(rows))));
            }
            progress?.Report(TenantRecoveryPhase.DataVerified);
            ct.ThrowIfCancellationRequested();

            // This private journal is deliberately outside public uploads. A previous unresolved attempt
            // is never automatically deleted or replayed, even when its DB commit outcome is unknown.
            operation = operationPath;
            Directory.CreateDirectory(operation);
            var journal = new RestoreJournal(2, tenant, targetDatabase!, Hash(JsonSerializer.Serialize(snapshot)),
                Hash(uploads), Hash(work), "staging");
            Journal(operation, journal);
            var stage = Path.Combine(operation, "files");
            Directory.CreateDirectory(stage);
            foreach (var file in snapshot.Files)
            {
                var path = Path.Combine(stage, file.Path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    65536, FileOptions.Asynchronous);
                await stream.WriteAsync(file.Data, ct);
                await stream.FlushAsync(ct);
                stream.Flush(true);
            }
            var staged = await ReadFiles(stage, ct);
            Require(staged.Select(f => (f.Path, f.Sha256)).SequenceEqual(snapshot.Files.Select(f => (f.Path, f.Sha256))), "FILE_INTEGRITY_FAILED");
            progress?.Report(TenantRecoveryPhase.FilesStaged);
            ct.ThrowIfCancellationRequested();
            CheckAncestors(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Journal(operation, journal with { Phase = "publishing" });
            Directory.Move(stage, destination);
            published = true;
            progress?.Report(TenantRecoveryPhase.FilesPublished);
            Journal(operation, journal with { Phase = "commit-intent" });
            ct.ThrowIfCancellationRequested();
            commitAttempted = true;
            await transaction.CommitAsync(ct);
            Journal(operation, journal with { Phase = "committed" });
            RemoveOwnedTree(operation, work);
            operation = null;
            return new(sourceReport, verified, 1, snapshot.Tables.Single(t => t.Name == "TenantDomains").Rows.Count,
                snapshot.Tables.Single(t => t.Name == "TenantMemberships").Rows.Count, staged.Count);
        }
        catch (Exception failure)
        {
            if (commitAttempted) throw new TenantRecoveryException("RESTORE_RECONCILIATION_REQUIRED");
            try
            {
                if (transaction != null) await transaction.RollbackAsync(CancellationToken.None);
                if (published) RemoveOwnedTree(destination!, Path.GetFullPath(uploadsRoot));
                if (operation != null) RemoveOwnedTree(operation, Path.GetFullPath(privateWorkRoot));
            }
            catch { throw new TenantRecoveryException("RESTORE_RECONCILIATION_REQUIRED"); }
            if (failure is OperationCanceledException) throw;
            if (failure is TenantRecoveryException) throw;
            throw new TenantRecoveryException("RESTORE_FAILED");
        }
        finally
        {
            try
            {
                if (transaction != null) await transaction.DisposeAsync();
                if (lease != null) await lease.DisposeAsync();
            }
            catch { throw new TenantRecoveryException("RESTORE_RECONCILIATION_REQUIRED"); }
        }
    }

    private static async Task CheckSequences(DbConnection connection, DbTransaction tx, Guid tenant,
        RestoreTable table, CancellationToken ct)
    {
        if (table.Rows.Count == 0) return;
        foreach (var column in table.Columns)
        {
            var sequence = await Rows(connection, tx, """
                SELECT json_build_object('Schema',n.nspname,'Name',c.relname,'Increment',s.seqincrement,'Cycle',s.seqcycle)::text
                FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_sequence s ON s.seqrelid=c.oid
                WHERE c.oid=pg_get_serial_sequence(@table,@column)::regclass
                """, tenant, ct, new Dictionary<string, object> { ["table"] = "public." + Q(table.Name), ["column"] = column });
            if (sequence.Count == 0) continue;
            using var metadata = JsonDocument.Parse(sequence.Single());
            var row = metadata.RootElement;
            Require(row.GetProperty("Schema").GetString() == "public" && row.GetProperty("Increment").GetInt64() == 1
                && !row.GetProperty("Cycle").GetBoolean(), "TARGET_SEQUENCE_UNSUPPORTED");
            var state = await Rows(connection, tx,
                $"SELECT json_build_object('Value',last_value,'Called',is_called)::text FROM public.{Q(row.GetProperty("Name").GetString()!)}", tenant, ct);
            using var status = JsonDocument.Parse(state.Single());
            var maximum = table.Rows.Max(json => JsonSerializer.Deserialize<JsonElement>(json).GetProperty(column).GetInt64());
            var last = status.RootElement.GetProperty("Value").GetInt64();
            Require(last > maximum || last == maximum && status.RootElement.GetProperty("Called").GetBoolean(), "TARGET_SEQUENCE_BEHIND");
        }
    }

    private static async Task Execute(DbConnection connection, DbTransaction tx, string sql, Guid tenant,
        CancellationToken ct, IReadOnlyDictionary<string, object>? parameters = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandTimeout = 35;
        command.CommandText = sql;
        var all = new Dictionary<string, object> { ["tenant"] = tenant };
        if (parameters != null) foreach (var pair in parameters) all.Add(pair.Key, pair.Value);
        foreach (var pair in all)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = pair.Key;
            parameter.Value = pair.Value;
            command.Parameters.Add(parameter);
        }
        await command.ExecuteNonQueryAsync(ct);
    }

    private void Journal(string operation, RestoreJournal journal)
    {
        var path = Path.Combine(operation, "journal.json");
        var next = Path.Combine(operation, "journal.next");
        using (var stream = new FileStream(next, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            // Bound to the exact authenticated snapshot, target database and private/public roots.
            // The envelope is private and authenticated separately from export packages.
            JsonSerializer.Serialize(stream, new { Version = 2, Protected = JournalProtector(journal.TenantId)
                .Protect(JsonSerializer.SerializeToUtf8Bytes(journal)) });
            stream.Flush(true);
        }
        File.Move(next, path, true);
    }

    private static bool Within(string path, string root, StringComparison comparison)
        => path.Equals(root, comparison) || path.StartsWith(root + Path.DirectorySeparatorChar, comparison);

    private static void RemoveOwnedTree(string path, string root)
    {
        var resolved = Path.GetFullPath(path);
        var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        Require(resolved.StartsWith(boundary, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal), "FILE_PATH_INVALID");
        CheckAncestors(resolved);
        if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
    }
    private sealed record RestoreColumn(string Name, string Generated);
    private sealed record RestoreTable(string Name, string[] Columns, string[] Keys, HashSet<string> NullableForeignKeys, List<string> Rows);
}
