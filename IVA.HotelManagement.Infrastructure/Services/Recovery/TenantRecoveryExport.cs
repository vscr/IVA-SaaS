using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace IVA.HotelManagement.Infrastructure.Services.Recovery;

public sealed record RecoveryTableSummary(string Table, int Rows, string Sha256);
public sealed record RecoveryCurrencyTotal(string Currency, decimal Amount);
public sealed record TenantRecoveryReport(Guid TenantId, DateTime CapturedAtUtc, string SchemaSha256,
    IReadOnlyList<RecoveryTableSummary> Tables, int GlobalDependencies, int Files, long FileBytes,
    string FilesSha256, IReadOnlyList<RecoveryCurrencyTotal> ReservationTotals, decimal LedgerTotalTry,
    IReadOnlyList<RecoveryCurrencyTotal> PaymentAmounts, IReadOnlyList<RecoveryCurrencyTotal> RefundAmounts)
{
    // Export integrity alone is deliberately never advertised as recovery acceptance.
    public bool RestoreAccepted => false;
    public bool ProductionAccepted => false;
}

public sealed class TenantRecoveryException(string code) : InvalidOperationException(code)
{
    public string Code => Message;
}

/// <summary>An authenticated, encrypted artifact. JSON serialization exposes only its safe inventory.</summary>
public sealed class TenantRecoveryPackage
{
    private readonly byte[] encrypted;
    internal TenantRecoveryPackage(byte[] encrypted, TenantRecoveryReport report)
        => (this.encrypted, Report) = (encrypted, report);
    public TenantRecoveryReport Report { get; }
    public int Length => encrypted.Length;
    public Task WriteToAsync(Stream privateDestination, CancellationToken ct = default)
        => privateDestination.WriteAsync(encrypted, ct).AsTask();
}

/// <summary>
/// Offline-copy rehearsal only: no web endpoint, DI registration or production database.
/// Caller must stop all writers to both the disposable DB and uploads tree for the whole capture.
/// PostgreSQL repeatable read does not provide a filesystem snapshot or stop external writers.
/// </summary>
public sealed partial class TenantRecoveryExport(IDataProtectionProvider protection)
{
    public const int MaxPackageBytes = 48 * 1024 * 1024;
    public const int MaxPlainBytes = 32 * 1024 * 1024;
    public const int MaxFileBytes = 8 * 1024 * 1024;
    public const int MaxFiles = 256;
    public const int MaxRows = 10000;
    private const int MaxRowChars = 1024 * 1024;
    private static readonly byte[] Magic = "IVA-TENANT-EXPORT-1\n"u8.ToArray();

    public async Task<TenantRecoveryPackage> CaptureOfflineCopyAsync(ApplicationDbContext db,
        string uploadsRoot, bool offlineCopyAcknowledged, CancellationToken ct = default)
    {
        try
        {
            Guard(db, offlineCopyAcknowledged);
            var tenantId = db.CurrentTenantId;
            var tenantRoot = Path.Combine(Path.GetFullPath(uploadsRoot), "tenants", tenantId.ToString("N"));
            CheckAncestors(tenantRoot);
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL TIME ZONE 'UTC'", ct);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '30s'", ct);
            var connection = db.Database.GetDbConnection();
            var sqlTransaction = transaction.GetDbTransaction();
            var catalog = await Rows(connection, sqlTransaction,
                "SELECT row_to_json(t)::text FROM public.\"Tenants\" t WHERE t.\"Id\"=@tenant", tenantId, ct);
            Require(catalog.Count == 1, "TENANT_NOT_FOUND");
            using (var row = JsonDocument.Parse(catalog[0]))
                Require(!row.RootElement.GetProperty("IsActive").GetBoolean()
                    && !row.RootElement.GetProperty("ChannexWebhookEnabled").GetBoolean(), "SOURCE_NOT_OFFLINE");

            var mapped = db.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null)
                .Select(t => new Table(t.GetSchema() ?? "public", t.GetTableName()!)).Distinct()
                .OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
            Require(mapped.All(t => t.Schema == "public"), "SCHEMA_UNSUPPORTED");
            var physical = await Rows(connection, sqlTransaction, """
                SELECT c.table_name FROM information_schema.columns c
                JOIN information_schema.tables t ON t.table_schema=c.table_schema AND t.table_name=c.table_name
                WHERE c.table_schema='public' AND c.column_name='TenantId' AND t.table_type='BASE TABLE'
                ORDER BY c.table_name COLLATE "C"
                """, tenantId, ct);
            Require(physical.SequenceEqual(mapped.Select(t => t.Name).Order(StringComparer.Ordinal)), "TENANT_TABLE_COVERAGE_MISMATCH");
            var schema = await ReadSchema(connection, sqlTransaction, tenantId, ct);
            var tables = new List<TableRows> { new("Tenants", catalog) };
            foreach (var table in mapped)
            {
                var rows = await Rows(connection, sqlTransaction,
                    $"SELECT row_to_json(t)::text FROM {table.Sql} t WHERE t.\"TenantId\"=@tenant", tenantId, ct);
                tables.Add(new(table.Name, rows));
                Require(tables.Sum(t => t.Rows.Count) <= MaxRows, "ROW_LIMIT");
                Require(tables.Sum(t => t.Rows.Sum(r => (long)Encoding.UTF8.GetByteCount(r))) <= MaxPlainBytes, "PACKAGE_LIMIT");
            }

            // Shared principals are dependencies, never silently owned or copied wholesale. Store their
            // PK + complete-row fingerprint, not passwords, claims, roles or other hotel memberships.
            var dependencies = new Dictionary<string, Dependency>(StringComparer.Ordinal);
            foreach (var type in db.Model.GetEntityTypes().Where(t => t.FindProperty("TenantId") != null))
            foreach (var fk in type.GetForeignKeys().Where(f => f.PrincipalEntityType.FindProperty("TenantId") == null
                         && f.PrincipalEntityType.ClrType != typeof(Tenant)))
            {
                var principal = fk.PrincipalEntityType;
                var pTable = new Table(principal.GetSchema() ?? "public", principal.GetTableName()!);
                var cTable = new Table(type.GetSchema() ?? "public", type.GetTableName()!);
                var pStore = StoreObjectIdentifier.Table(pTable.Name, principal.GetSchema());
                var cStore = StoreObjectIdentifier.Table(cTable.Name, type.GetSchema());
                var join = string.Join(" AND ", fk.Properties.Select((p, i) =>
                    $"c.{Q(p.GetColumnName(cStore)!)}=p.{Q(fk.PrincipalKey.Properties[i].GetColumnName(pStore)!)}"));
                var rows = await Rows(connection, sqlTransaction,
                    $"SELECT row_to_json(p)::text FROM {pTable.Sql} p WHERE EXISTS (SELECT 1 FROM {cTable.Sql} c WHERE c.\"TenantId\"=@tenant AND {join})", tenantId, ct);
                foreach (var json in rows)
                {
                    using var doc = JsonDocument.Parse(json);
                    var key = JsonSerializer.Serialize(principal.FindPrimaryKey()!.Properties.ToDictionary(
                        p => p.GetColumnName(pStore)!, p => doc.RootElement.GetProperty(p.GetColumnName(pStore)!).Clone()));
                    dependencies[pTable.Name + ":" + key] = new(pTable.Name, key, Hash(json));
                    Require(dependencies.Count <= MaxRows, "DEPENDENCY_LIMIT");
                }
            }
            var files = await ReadFiles(tenantRoot, ct);
            ValidateReferences(tables, files, tenantId);
            var snapshot = new Snapshot(1, tenantId, DateTime.UtcNow, schema, tables,
                dependencies.Values.OrderBy(d => d.Table, StringComparer.Ordinal).ThenBy(d => d.Key, StringComparer.Ordinal).ToList(), files,
                new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).Database);
            var plain = JsonSerializer.SerializeToUtf8Bytes(snapshot);
            Require(plain.Length <= MaxPlainBytes, "PACKAGE_LIMIT");
            var encrypted = Magic.Concat(Protector(tenantId).Protect(plain)).ToArray();
            Require(encrypted.Length <= MaxPackageBytes, "PACKAGE_LIMIT");
            await transaction.CommitAsync(ct); // read-only; never changes application records
            return new(encrypted, Report(snapshot));
        }
        catch (OperationCanceledException) { throw; }
        catch (TenantRecoveryException) { throw; }
        catch (Exception) { throw new TenantRecoveryException("EXPORT_FAILED"); } // never surface provider data/paths
    }

    private static async Task<List<string>> ReadSchema(DbConnection connection, DbTransaction sqlTransaction,
        Guid tenantId, CancellationToken ct)
    {
        var schema = await Rows(connection, sqlTransaction, """
                SELECT json_build_array(c.relname,a.attname,format_type(a.atttypid,a.atttypmod),a.attnotnull,
                    a.attidentity,a.attgenerated,pg_get_expr(d.adbin,d.adrelid))::text
                FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                LEFT JOIN pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
                WHERE n.nspname='public' AND c.relkind IN ('r','p') AND a.attnum>0 AND NOT a.attisdropped
                UNION ALL SELECT json_build_array(c.relname,k.conname,pg_get_constraintdef(k.oid),k.convalidated)::text
                FROM pg_constraint k JOIN pg_class c ON c.oid=k.conrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname='public'
                UNION ALL SELECT json_build_array(tablename,indexname,indexdef)::text FROM pg_indexes WHERE schemaname='public'
                """, tenantId, ct);
        var migrations = await Rows(connection, sqlTransaction,
            "SELECT row_to_json(t)::text FROM public.\"__EFMigrationsHistory\" t", tenantId, ct);
        Require(migrations.Count > 0, "MIGRATION_HISTORY_MISSING");
        schema.AddRange(migrations);
        schema.Sort(StringComparer.Ordinal);
        return schema;
    }

    public async Task<TenantRecoveryReport> VerifyAsync(Stream encryptedPackage, Guid expectedTenantId,
        CancellationToken ct = default)
    {
        try { return Report(await OpenSnapshot(encryptedPackage, expectedTenantId, ct)); }
        catch (OperationCanceledException) { throw; }
        catch (TenantRecoveryException) { throw; }
        catch (Exception) { throw new TenantRecoveryException("PACKAGE_INVALID"); }
    }

    private async Task<Snapshot> OpenSnapshot(Stream encryptedPackage, Guid expectedTenantId,
        CancellationToken ct = default)
    {
        try
        {
            Require(expectedTenantId != Guid.Empty, "TENANT_REQUIRED");
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            int read;
            while ((read = await encryptedPackage.ReadAsync(chunk, ct)) != 0)
            {
                Require(buffer.Length + read <= MaxPackageBytes, "PACKAGE_LIMIT");
                await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
            }
            var bytes = buffer.ToArray();
            Require(bytes.Length > Magic.Length && bytes.AsSpan(0, Magic.Length).SequenceEqual(Magic), "PACKAGE_INVALID");
            var plain = Protector(expectedTenantId).Unprotect(bytes[Magic.Length..]);
            Require(plain.Length <= MaxPlainBytes, "PACKAGE_LIMIT");
            var snapshot = JsonSerializer.Deserialize<Snapshot>(plain);
            Require(snapshot != null && snapshot.Version == 1 && snapshot.TenantId == expectedTenantId, "PACKAGE_INVALID");
            Validate(snapshot!);
            ct.ThrowIfCancellationRequested();
            return snapshot!;
        }
        catch (OperationCanceledException) { throw; }
        catch (TenantRecoveryException) { throw; }
        catch (Exception) { throw new TenantRecoveryException("PACKAGE_INVALID"); }
    }

    private IDataProtector Protector(Guid tenantId) => protection.CreateProtector("IVA.TenantRecovery.OfflineExport.v1", tenantId.ToString("N"));
    private static void Guard(ApplicationDbContext db, bool offline)
    {
        Require(offline, "OFFLINE_ACKNOWLEDGEMENT_REQUIRED");
        Require(db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL", "PROVIDER_UNSUPPORTED");
        var c = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        Require(c.Host is "localhost" or "127.0.0.1" && DatabaseName().IsMatch(c.Database ?? ""), "SOURCE_NOT_ISOLATED_REHEARSAL");
        Require(db.CurrentTenantId != Guid.Empty, "TENANT_REQUIRED");
        Require(!db.ChangeTracker.HasChanges() && db.Database.CurrentTransaction == null, "CONTEXT_NOT_CLEAN");
    }

    private static async Task<List<string>> Rows(DbConnection connection, DbTransaction transaction, string sql,
        Guid tenantId, CancellationToken ct, IReadOnlyDictionary<string, object>? extraParameters = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 35;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "tenant";
        parameter.Value = tenantId;
        command.Parameters.Add(parameter);
        if (extraParameters != null)
            foreach (var pair in extraParameters)
            {
                var extra = command.CreateParameter();
                extra.ParameterName = pair.Key;
                extra.Value = pair.Value;
                command.Parameters.Add(extra);
            }
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        var result = new List<string>();
        long size = 0;
        while (await reader.ReadAsync(ct))
        {
            using var text = reader.GetTextReader(0);
            var value = new StringBuilder();
            var chunk = new char[8192];
            int count;
            while ((count = await text.ReadAsync(chunk.AsMemory(), ct)) != 0)
            {
                Require(value.Length + count <= MaxRowChars, "ROW_SIZE_LIMIT");
                value.Append(chunk, 0, count);
            }
            var row = value.ToString();
            size += Encoding.UTF8.GetByteCount(row);
            Require(size <= MaxPlainBytes && result.Count < MaxRows, "ROW_LIMIT");
            result.Add(row);
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static async Task<List<StoredFile>> ReadFiles(string root, CancellationToken ct)
    {
        var files = new List<StoredFile>();
        if (!Directory.Exists(root)) return files;
        var pending = new Stack<string>();
        pending.Push(root);
        var entries = 0;
        long total = 0;
        while (pending.TryPop(out var directory))
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            ct.ThrowIfCancellationRequested();
            Require(++entries <= 1024, "FILE_ENTRY_LIMIT");
            var attributes = File.GetAttributes(path);
            Require(!attributes.HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            ValidatePath(relative);
            if (attributes.HasFlag(FileAttributes.Directory)) { pending.Push(path); continue; }
            Require(files.Count < MaxFiles, "FILE_LIMIT");
            var before = new FileInfo(path);
            var length = before.Length;
            var modified = before.LastWriteTimeUtc;
            Require(length <= MaxFileBytes && total + length <= MaxPlainBytes / 2, "FILE_SIZE_LIMIT");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var data = new byte[checked((int)length)];
            await stream.ReadExactlyAsync(data, ct);
            Require(stream.ReadByte() == -1, "FILE_CHANGED");
            before.Refresh();
            Require(before.Exists && before.Length == length && before.LastWriteTimeUtc == modified, "FILE_CHANGED");
            total += length;
            files.Add(new(relative, data, Hash(data)));
        }
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
    }

    private static void CheckAncestors(string path)
    {
        for (var entry = new DirectoryInfo(path); entry != null; entry = entry.Parent)
        {
            try
            {
                var attributes = File.GetAttributes(entry.FullName);
                Require(!attributes.HasFlag(FileAttributes.ReparsePoint), "FILE_LINK_REJECTED");
                Require(attributes.HasFlag(FileAttributes.Directory), "FILE_PATH_INVALID");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void ValidatePath(string relative) => Require(relative.Length is > 0 and <= 500
        && relative.Split('/').All(p => p.Length > 0 && p is not "." and not ".." && !p.EndsWith('.') && !p.EndsWith(' ')
            && !p.Any(c => char.IsControl(c) || "\\:*?\"<>|%".Contains(c))), "FILE_PATH_INVALID");

    private static void ValidateReferences(List<TableRows> tables, List<StoredFile> files, Guid tenantId)
    {
        var prefix = "/uploads/tenants/" + tenantId.ToString("N") + "/";
        var paths = files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var table in tables.Where(t => t.Name != "Tenants"))
        foreach (var row in table.Rows)
        {
            using var doc = JsonDocument.Parse(row);
            Visit(doc.RootElement, 0);
        }
        void Visit(JsonElement value, int depth)
        {
            Require(depth <= 32, "JSON_DEPTH_LIMIT");
            if (value.ValueKind == JsonValueKind.Object)
                foreach (var property in value.EnumerateObject()) Visit(property.Value, depth + 1);
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray()) Visit(item, depth + 1);
            else if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()!;
                // SiteSetting hero/slide values can themselves be serialized JSON.
                if (text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('['))
                {
                    JsonDocument? nested = null;
                    try { nested = JsonDocument.Parse(text); } catch (JsonException) { }
                    if (nested != null) { using (nested) Visit(nested.RootElement, depth + 1); return; }
                }
                foreach (Match match in UploadReference().Matches(text))
                {
                    var reference = match.Value.Split('?', '#')[0];
                    Require(reference.StartsWith(prefix, StringComparison.Ordinal), "FOREIGN_OR_LEGACY_UPLOAD_REFERENCE");
                    var relative = reference[prefix.Length..];
                    ValidatePath(relative);
                    Require(paths.Contains(relative), "UPLOAD_REFERENCE_MISSING");
                }
            }
        }
    }

    private static void Validate(Snapshot snapshot)
    {
        Require(snapshot.Tables.Count > 2 && snapshot.Tables.Select(t => t.Name).Distinct().Count() == snapshot.Tables.Count
            && snapshot.Tables.Sum(t => t.Rows.Count) <= MaxRows && snapshot.Dependencies.Count <= MaxRows
            && snapshot.Files.Count <= MaxFiles && snapshot.Files.Select(f => f.Path).Distinct().Count() == snapshot.Files.Count,
            "PACKAGE_INVALID");
        Require(snapshot.Tables.Single(t => t.Name == "Tenants").Rows.Count == 1, "PACKAGE_INVALID");
        foreach (var table in snapshot.Tables)
        foreach (var row in table.Rows)
        {
            using var doc = JsonDocument.Parse(row);
            Require(doc.RootElement.GetProperty(table.Name == "Tenants" ? "Id" : "TenantId").GetGuid() == snapshot.TenantId,
                "PACKAGE_TENANT_MISMATCH");
        }
        foreach (var file in snapshot.Files)
        {
            ValidatePath(file.Path);
            Require(file.Data.Length <= MaxFileBytes && Hash(file.Data) == file.Sha256, "FILE_INTEGRITY_FAILED");
        }
        Require(snapshot.Files.Sum(f => (long)f.Data.Length) <= MaxPlainBytes / 2, "FILE_SIZE_LIMIT");
        ValidateReferences(snapshot.Tables, snapshot.Files, snapshot.TenantId);
    }

    private static TenantRecoveryReport Report(Snapshot snapshot)
    {
        IEnumerable<JsonElement> Values(string table) => snapshot.Tables.Single(t => t.Name == table).Rows
            .Select(r => JsonSerializer.Deserialize<JsonElement>(r));
        RecoveryCurrencyTotal[] Totals(string table, string amount) => Values(table)
            .GroupBy(r => r.GetProperty("Currency").GetString()!).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new RecoveryCurrencyTotal(g.Key, g.Sum(r => r.GetProperty(amount).GetDecimal()))).ToArray();
        return new(snapshot.TenantId, snapshot.CapturedAtUtc, Hash(JsonSerializer.Serialize(snapshot.Schema)),
            snapshot.Tables.Select(t => new RecoveryTableSummary(t.Name, t.Rows.Count, Hash(JsonSerializer.Serialize(t.Rows)))).ToArray(),
            snapshot.Dependencies.Count, snapshot.Files.Count, snapshot.Files.Sum(f => (long)f.Data.Length),
            Hash(JsonSerializer.Serialize(snapshot.Files.Select(f => new { f.Path, f.Sha256 }))),
            Totals("Reservations", "TotalPrice"), Values("PaymentEntries").Sum(r => r.GetProperty("Amount").GetDecimal()),
            Totals("Payments", "Amount"), Totals("PaymentRefunds", "Amount"));
    }

    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Q(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
    private static void Require([DoesNotReturnIf(false)] bool condition, string code) { if (!condition) throw new TenantRecoveryException(code); }
    private sealed record Table(string Schema, string Name) { public string Sql => Q(Schema) + "." + Q(Name); }
    private sealed record TableRows(string Name, List<string> Rows);
    private sealed record Dependency(string Table, string Key, string RowSha256);
    private sealed record StoredFile(string Path, byte[] Data, string Sha256);
    private sealed record Snapshot(int Version, Guid TenantId, DateTime CapturedAtUtc, List<string> Schema,
        List<TableRows> Tables, List<Dependency> Dependencies, List<StoredFile> Files, string? SourceDatabase = null);
    [GeneratedRegex("^IVA_TenantRecovery_[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatabaseName();
    [GeneratedRegex("/uploads/[^\\s\"'<>\\\\]*", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UploadReference();
}
