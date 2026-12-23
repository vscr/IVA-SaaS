using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

// A hotel takes OTA records from one source at a time: iCal or Channex. Every writer takes this lock in its
// open transaction before any room lock or domain write, and decides from committed state read under it.
public static class ChannelSourceGuard
{
    public const string IcalSettingKey = "ical_sync_enabled";

    public static async Task AcquireAsync(ApplicationDbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql()) return;
        if (db.Database.CurrentTransaction == null || db.CurrentTenantId == Guid.Empty)
            throw new InvalidOperationException("Kanal kaynağı kilidi otel transaction'ı gerektirir.");
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
            new object[] { AdvisoryLockKey.From($"IVA.ChannelSource:{db.CurrentTenantId:N}") }, ct);
    }

    // Channex wins while it is active, so the two sources can never write at the same time.
    public static async Task<bool> IcalMayWriteAsync(ApplicationDbContext db, CancellationToken ct = default) =>
        !await ChannexMayWriteAsync(db, ct);

    public static async Task<bool> ChannexMayWriteAsync(ApplicationDbContext db, CancellationToken ct = default)
    {
        await AcquireAsync(db, ct);
        return await db.Tenants.AsNoTracking().AnyAsync(t => t.Id == db.CurrentTenantId && t.ChannexWebhookEnabled, ct);
    }
}
