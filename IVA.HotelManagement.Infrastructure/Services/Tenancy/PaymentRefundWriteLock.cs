using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

/// <summary>Short local claim/result transactions; never held during the provider request.</summary>
public static class PaymentRefundWriteLock
{
    public static async Task<T> RunAsync<T>(ApplicationDbContext db, int paymentId, Func<Task<T>> work)
    {
        if (!db.Database.IsRelational()) return await work();
        if (db.Database.CurrentTransaction != null)
            throw new InvalidOperationException("İade işlemi dış transaction içinde başlatılamaz.");
        if (db.CurrentTenantId == Guid.Empty) throw new InvalidOperationException("Tenant bağlamı gerekli.");
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
                AdvisoryLockKey.From($"IVA.PaymentRefund:{db.CurrentTenantId:N}:{paymentId}"));
        var result = await work();
        await transaction.CommitAsync();
        return result;
    }
}
