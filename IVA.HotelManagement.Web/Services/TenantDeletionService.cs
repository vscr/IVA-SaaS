using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Platform;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Services;

public sealed record TenantDeletionTableCount(string Table, int Rows);

public sealed record TenantDeletionPreview(Guid TenantId, string Slug, string Name, TenantKind Kind, bool IsActive,
    IReadOnlyList<string> Blockers, IReadOnlyList<TenantDeletionTableCount> Tables, int FileCount,
    int AccountsToDelete, int AccountsToKeep)
{
    public bool CanDelete => Blockers.Count == 0;
    public int TotalRows => Tables.Sum(t => t.Rows);
}

public sealed record TenantDeletionResult(string Slug, string Name, int Rows, int FileCount, bool FilesDeleted,
    int AccountsDeleted, int AccountsKept);

/// <summary>
/// Deletes a Demo hotel completely: every row of every table that has a TenantId column (taken from the EF
/// model, never a hand-kept list), the hotel's domain, memberships, settings and stored secrets, its queues,
/// its platform subscription rows, the accounts that belong to no other hotel, and finally its files on disk.
/// One database transaction; files are removed only after it commits. Live hotels are never deleted, and a
/// Demo hotel must first be suspended and have Channex fully closed (no remote webhook). This service never
/// calls Channex. A platform-level <see cref="TenantDeletionRecord"/> with counts only is kept.
/// </summary>
public sealed class TenantDeletionService(ApplicationDbContext db, UserManager<ApplicationUser> users,
    PlatformAuthorization platform, ImageVariantService files, ILogger<TenantDeletionService> logger)
{
    // Platform tables keyed by HotelId (not TenantId). Any other non-hotel table referencing Tenants would
    // block the final delete, so the model check below refuses to run instead of failing half way.
    private static readonly Type[] LedgerTypes = [typeof(TenantSubscription), typeof(TenantSubscriptionChange), typeof(PlatformCollection)];

    public async Task<TenantDeletionPreview?> PreviewAsync(Guid tenantId, CancellationToken ct = default)
    {
        RequirePlatformScope();
        var tenant = await db.Tenants.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant is null) return null;
        var tables = new List<TenantDeletionTableCount>();
        foreach (var table in ScopedTables(db.Model))
        {
            // Only quoted identifiers from the EF model form the SQL; tenantId remains a bound value.
            var countSql = $"SELECT count(*)::int AS \"Value\" FROM {table.Sql} WHERE \"TenantId\" = {{0}}";
            var rows = await db.Database.SqlQueryRaw<int>(countSql, tenantId).SingleAsync(ct);
            if (rows > 0) tables.Add(new(table.Name, rows));
        }
        var (delete, keep) = await ClassifyAccountsAsync(tenantId, ct);
        return new(tenant.Id, tenant.Slug, tenant.Name, tenant.Kind, tenant.IsActive, await BlockersAsync(tenant, ct),
            tables.OrderBy(t => t.Table, StringComparer.Ordinal).ToList(), files.CountTenantFiles(tenantId), delete.Count, keep.Count);
    }

    public async Task<TenantDeletionResult> DeleteAsync(Guid tenantId, string? typedSlug, bool confirmed,
        string actorUserId, string actorName, CancellationToken ct = default)
    {
        RequirePlatformScope();
        if (!db.Database.IsNpgsql()) throw new InvalidOperationException("Otel silme yalnız PostgreSQL üzerinde çalışır.");
        if (!confirmed) throw new InvalidOperationException("Silme için onay kutusunu işaretleyin.");
        if (string.IsNullOrWhiteSpace(actorUserId)) throw new UnauthorizedAccessException("Silme için geçerli platform kullanıcısı gerekir.");
        var scoped = ScopedTables(db.Model);
        var order = DeleteOrder(db.Model, scoped);

        // Same lock as suspension and every Channex writer: no worker or webhook runs while rows disappear.
        await using var gate = new ChannexDatabaseLock(db, tenantId);
        await gate.AcquireAsync(ct);
        int fileCount;
        string slug, name;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int accountsDeleted = 0, accountsKept = 0;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            try
            {
                var tenant = await db.Tenants.FromSqlRaw("SELECT * FROM public.\"Tenants\" WHERE \"Id\" = {0} FOR UPDATE", tenantId)
                    .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("Otel bulunamadı.");
                if (!string.Equals((typedSlug ?? "").Trim(), tenant.Slug, StringComparison.Ordinal))
                    throw new InvalidOperationException("Yazılan kısa ad otelin kısa adıyla birebir aynı değil.");
                var blockers = await BlockersAsync(tenant, ct);
                if (blockers.Count > 0) throw new InvalidOperationException(string.Join(" ", blockers));
                (slug, name) = (tenant.Slug, tenant.Name);
                var (deleteAccounts, keepAccounts) = await ClassifyAccountsAsync(tenantId, ct);
                fileCount = files.CountTenantFiles(tenantId);

                // 1) Break optional links between hotel rows so the ordered deletes never trip a RESTRICT FK.
                foreach (var table in scoped)
                foreach (var column in table.NullableHotelForeignKeyColumns)
                {
                    // Table/column names come from the EF model and are identifier-quoted, never request values.
                    var unlinkSql = $"UPDATE {table.Sql} SET {Q(column)} = NULL WHERE \"TenantId\" = {{0}} AND {Q(column)} IS NOT NULL";
                    await db.Database.ExecuteSqlRawAsync(unlinkSql, [tenantId], ct);
                }
                // 2) Children before parents (required FKs), each table filtered by this hotel only.
                foreach (var table in order)
                {
                    var deleteSql = $"DELETE FROM {table.Sql} WHERE \"TenantId\" = {{0}}";
                    var rows = await db.Database.ExecuteSqlRawAsync(deleteSql, [tenantId], ct);
                    if (rows > 0) counts[table.Name] = rows;
                }
                // 3) Accounts that belonged only to this hotel. A platform owner and an account that is still a
                //    member elsewhere are never deleted; an account another table still needs is kept as well.
                accountsKept = keepAccounts.Count;
                foreach (var userId in deleteAccounts)
                {
                    var savepoint = "account_" + accountsDeleted + "_" + accountsKept;
                    await tx.CreateSavepointAsync(savepoint, ct);
                    try
                    {
                        var user = await users.FindByIdAsync(userId);
                        var result = user is null ? IdentityResult.Success : await users.DeleteAsync(user);
                        if (!result.Succeeded) throw new InvalidOperationException("Hesap silinemedi.");
                        accountsDeleted++;
                    }
                    catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
                    {
                        await tx.RollbackToSavepointAsync(savepoint, ct);
                        db.ChangeTracker.Clear();
                        accountsKept++;
                    }
                }
                // 4) Platform ledger rows of this hotel, then the catalog row itself.
                await DeleteLedgerAsync(tenantId, counts, ct);
                await db.Database.ExecuteSqlRawAsync("DELETE FROM public.\"Tenants\" WHERE \"Id\" = {0}", [tenantId], ct);
                counts["Tenants"] = 1;

                db.TenantDeletionRecords.Add(new TenantDeletionRecord
                {
                    DeletedTenantId = tenantId, Slug = slug, Name = name, Kind = tenant.Kind, DeletedAtUtc = DateTime.UtcNow,
                    ActorUserId = actorUserId, ActorName = Truncate(actorName, 256),
                    TableCountsJson = JsonSerializer.Serialize(counts.OrderBy(c => c.Key, StringComparer.Ordinal).ToDictionary()),
                    FileCount = fileCount, AccountsDeleted = accountsDeleted, AccountsKept = accountsKept
                });
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                throw;
            }
        }

        // Files only after the commit: a failed transaction never leaves a hotel without its images.
        var filesDeleted = true;
        try { files.PurgeTenant(tenantId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            filesDeleted = false;
            logger.LogWarning("Deleted hotel files could not be removed: {TenantId}, {ErrorType}", tenantId, ex.GetType().Name);
        }
        logger.LogInformation("Demo hotel deleted: {TenantId}, {Rows} rows, {Files} files", tenantId, counts.Values.Sum(), fileCount);
        return new(slug, name, counts.Values.Sum(), fileCount, filesDeleted, accountsDeleted, accountsKept);
    }

    // ---- Preconditions (shown on the confirmation screen and re-checked inside the delete transaction) ----

    private async Task<List<string>> BlockersAsync(Tenant tenant, CancellationToken ct)
    {
        var blockers = new List<string>();
        if (tenant.Kind != TenantKind.Demo) blockers.Add("Yalnız Demo oteller silinebilir; bu otel Canlı.");
        if (tenant.IsActive) blockers.Add("Otel etkin. Önce oteli askıya alın.");
        if (ModuleKeys.ReadAllowed(tenant.AllowedModulesJson).Contains(ModuleKeys.ChannelChannex) || tenant.ChannexWebhookEnabled)
            blockers.Add("Channex açık. Önce otel sayfasındaki Channex bölümünden Channex'i kapatın.");
        if (!string.IsNullOrWhiteSpace(tenant.ChannexWebhookExternalId))
            blockers.Add("Channex'te bu otelin webhook kaydı hâlâ duruyor. Channex kapatma işlemini yeniden deneyip uzak kaydın kalktığını görün.");
        if (await LedgerBlockerAsync(tenant.Id, ct) is { } ledger) blockers.Add(ledger);
        return blockers;
    }

    // ---- Platform ledger policy (decided 06.11.2026) ----
    // Collections are financial records, so a hotel with any collection (reversals included) is never deleted.
    // Its subscription and subscription history carry no money movement and go with the hotel.
    private async Task<string?> LedgerBlockerAsync(Guid tenantId, CancellationToken ct)
    {
        var collections = await db.PlatformCollections.CountAsync(c => c.HotelId == tenantId, ct);
        return collections == 0 ? null
            : $"Bu otelin {collections} platform tahsilat kaydı var. Mali kayıtlar silinmediği için otel silinemez.";
    }

    private async Task DeleteLedgerAsync(Guid tenantId, Dictionary<string, int> counts, CancellationToken ct)
    {
        var changes = await db.Database.ExecuteSqlRawAsync("DELETE FROM public.\"TenantSubscriptionChanges\" WHERE \"HotelId\" = {0}", [tenantId], ct);
        var subscriptions = await db.Database.ExecuteSqlRawAsync("DELETE FROM public.\"TenantSubscriptions\" WHERE \"HotelId\" = {0}", [tenantId], ct);
        if (changes > 0) counts["TenantSubscriptionChanges"] = changes;
        if (subscriptions > 0) counts["TenantSubscriptions"] = subscriptions;
    }

    private async Task<(List<string> Delete, List<string> Keep)> ClassifyAccountsAsync(Guid tenantId, CancellationToken ct)
    {
        var members = await db.TenantMemberships.AsNoTracking().Where(m => m.TenantId == tenantId)
            .Select(m => new
            {
                m.User,
                Elsewhere = db.TenantMemberships.Any(o => o.UserId == m.UserId && o.TenantId != tenantId)
            }).ToListAsync(ct);
        var delete = new List<string>();
        var keep = new List<string>();
        foreach (var member in members)
            (member.Elsewhere || platform.IsConfiguredOwner(member.User) ? keep : delete).Add(member.User.Id);
        return (delete, keep);
    }

    private void RequirePlatformScope()
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Otel yalnız platform üzerinden silinebilir.");
    }

    // ---- Model-driven table set and order ----

    public sealed record ScopedTable(string Schema, string Name, IReadOnlyList<string> NullableHotelForeignKeyColumns)
    {
        public string Sql => $"{Q(Schema)}.{Q(Name)}";
    }

    // Every mapped table with a TenantId column. Also verifies that nothing outside this set and the known
    // ledger tables points at Tenants or at a hotel table (such a row would block or survive the delete).
    public static IReadOnlyList<ScopedTable> ScopedTables(IModel model)
    {
        var scopedTypes = model.GetEntityTypes().Where(IsScoped).ToArray();
        foreach (var type in model.GetEntityTypes().Where(t => !IsScoped(t) && t.ClrType != typeof(Tenant) && !LedgerTypes.Contains(t.ClrType)))
        foreach (var fk in type.GetForeignKeys())
            if (fk.PrincipalEntityType.ClrType == typeof(Tenant) || IsScoped(fk.PrincipalEntityType))
                throw new InvalidOperationException($"'{type.GetTableName()}' tablosu otel verisine bağlı ama silme kapsamında değil.");
        foreach (var type in LedgerTypes.Select(t => model.FindEntityType(t)))
            if (type == null) throw new InvalidOperationException("Platform defter tabloları modelde bulunamadı.");
        return scopedTypes.Select(t =>
        {
            var store = StoreObjectIdentifier.Table(t.GetTableName()!, t.GetSchema());
            var nullable = t.GetForeignKeys().Where(f => IsScoped(f.PrincipalEntityType))
                .SelectMany(f => f.Properties).Where(p => p.IsNullable && p.Name != "TenantId")
                .Select(p => p.GetColumnName(store)!).Distinct().Order(StringComparer.Ordinal).ToList();
            return new ScopedTable(t.GetSchema() ?? "public", t.GetTableName()!, nullable);
        }).DistinctBy(t => t.Name).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
    }

    // Tables in an order where no remaining table still holds a required FK to the next one.
    public static IReadOnlyList<ScopedTable> DeleteOrder(IModel model, IReadOnlyList<ScopedTable> tables)
    {
        var requiredParents = tables.ToDictionary(t => t.Name, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var type in model.GetEntityTypes().Where(IsScoped))
        foreach (var fk in type.GetForeignKeys().Where(f => IsScoped(f.PrincipalEntityType)))
        {
            if (fk.Properties.Any(p => p.IsNullable && p.Name != "TenantId")) continue; // nulled first
            var child = type.GetTableName()!;
            var parent = fk.PrincipalEntityType.GetTableName()!;
            if (child == parent) throw new InvalidOperationException($"'{child}' tablosunda zorunlu kendine bağlantı var; silme sırası kurulamaz.");
            requiredParents[child].Add(parent);
        }
        var remaining = tables.ToList();
        var ordered = new List<ScopedTable>();
        while (remaining.Count > 0)
        {
            var next = remaining.FirstOrDefault(t => !remaining.Any(other => other.Name != t.Name && requiredParents[other.Name].Contains(t.Name)))
                ?? throw new InvalidOperationException("Otel tablolarında zorunlu döngüsel bağlantı var; silme sırası kurulamaz.");
            ordered.Add(next);
            remaining.Remove(next);
        }
        return ordered;
    }

    private static bool IsScoped(IReadOnlyEntityType type) =>
        type.FindProperty("TenantId") != null && type.GetTableName() != null && !type.IsOwned();

    private static string Q(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
