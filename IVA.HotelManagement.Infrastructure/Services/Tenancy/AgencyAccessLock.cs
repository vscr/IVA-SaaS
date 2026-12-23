using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Acquired before room allocation locks. Permission/activity edits and deletion participate
// in the same transaction gate as bookings; each hotel/agency has an independent key.
public static class AgencyAccessLock
{
    public static async Task<T> RunAsync<T>(ApplicationDbContext db, int agencyId, Func<Task<T>> work)
    {
        if (!db.Database.IsRelational()) return await work();
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        if (db.Database.IsNpgsql())
        {
            if (db.CurrentTenantId == Guid.Empty) throw new InvalidOperationException("Tenant bağlamı olmadan acente işlemi yapılamaz.");
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
                new object[] { AdvisoryLockKey.From($"IVA.AgencyAccess:{db.CurrentTenantId:N}:{agencyId}") });
        }
        try
        {
            var result = await work();
            if (tx != null) await tx.CommitAsync();
            return result;
        }
        catch
        {
            if (tx != null) await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear(); throw;
        }
    }
}
