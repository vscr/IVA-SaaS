using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

/// <summary>
/// Serializes every write that allocates room-nights (website, admin/calendar, agency and Channex) so the
/// availability re-check and the insert/update are atomic. Locks are PostgreSQL transaction-scoped advisory
/// locks keyed by tenant + room, always taken in ascending room order so multi-room work cannot deadlock, and
/// released by PostgreSQL on commit or rollback.
/// </summary>
public static class RoomAllocationLock
{
    /// <summary>Runs <paramref name="work"/> inside a transaction (joined if one is already open) after locking
    /// the rooms. Work must validate before writing: a returned failure commits nothing it did not write.</summary>
    public static async Task<T> RunAsync<T>(ApplicationDbContext db, IEnumerable<int> roomIds, Func<Task<T>> work,
        CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
            return await work(); // EF InMemory (tests) has neither transactions nor advisory locks.
        var ownsTransaction = db.Database.CurrentTransaction == null;
        await using var transaction = ownsTransaction ? await db.Database.BeginTransactionAsync(ct) : null;
        await AcquireAsync(db, roomIds, ct);
        var result = await work();
        if (transaction != null) await transaction.CommitAsync(ct);
        return result;
    }

    /// <summary>Locks the rooms for the caller's open transaction (e.g. Channex's revision transaction).</summary>
    public static async Task AcquireAsync(ApplicationDbContext db, IEnumerable<int> roomIds, CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql()) return;
        if (db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("Oda tahsis kilidi yalnız açık bir veritabanı transaction'ı içinde alınabilir.");
        var tenantId = db.CurrentTenantId;
        if (tenantId == Guid.Empty)
            throw new InvalidOperationException("Tenant bağlamı olmadan oda tahsis kilidi alınamaz.");
        foreach (var roomId in roomIds.Distinct().Order())
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
                new object[] { AdvisoryLockKey.From($"IVA.RoomAllocation:{tenantId:N}:{roomId}") }, ct);
    }
}
