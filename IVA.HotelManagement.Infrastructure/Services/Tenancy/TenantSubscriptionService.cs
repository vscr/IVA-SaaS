using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public sealed record SubscriptionUpdate(DateOnly PeriodStart, DateOnly PeriodEnd, decimal Fee,
    SubscriptionState State, long ExpectedRevision, string Reason);

public sealed class TenantSubscriptionService(ApplicationDbContext db, TimeProvider? clock = null)
{
    private TimeProvider Clock => clock ?? TimeProvider.System;

    private void CheckReadScope(Guid id)
    {
        if (db.CurrentTenantId != Guid.Empty && db.CurrentTenantId != id)
            throw new UnauthorizedAccessException("Başka otelin lisansı okunamaz.");
    }

    public Task<TenantSubscription?> GetAsync(Guid id, CancellationToken ct = default)
    {
        CheckReadScope(id);
        return db.TenantSubscriptions.AsNoTracking().SingleOrDefaultAsync(s => s.HotelId == id, ct);
    }

    public async Task<SubscriptionStatus> GetStatusAsync(Guid id, CancellationToken ct = default)
    {
        CheckReadScope(id);
        var timezone = await db.Tenants.Where(t => t.Id == id).Select(t => t.TimeZoneId).SingleAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Clock.GetUtcNow(), TenantTimeZone.Resolve(timezone)).DateTime);
        return SubscriptionPolicy.Evaluate(await GetAsync(id, ct), today);
    }

    public Task<List<TenantSubscriptionChange>> HistoryAsync(Guid id, CancellationToken ct = default)
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Lisans değişiklik geçmişi yalnız platform içindir.");
        return db.TenantSubscriptionChanges.AsNoTracking().Where(c => c.HotelId == id)
            .OrderByDescending(c => c.Revision).Take(50).ToListAsync(ct);
    }

    public async Task UpdateAsync(Guid id, SubscriptionUpdate input, string actorId, CancellationToken ct = default)
    {
        if (db.CurrentTenantId != Guid.Empty) throw new UnauthorizedAccessException("Lisans yalnız platform üzerinden değiştirilebilir.");
        if (input.PeriodEnd < input.PeriodStart) throw new ArgumentException("Dönem sonu başlangıçtan önce olamaz.");
        if (input.Fee < 0 || input.Fee > 9999999999999999.99m || decimal.Round(input.Fee, 2) != input.Fee)
            throw new ArgumentException("Dönem ücreti negatif olamaz ve en fazla iki ondalık basamak içerebilir.");
        if (!Enum.IsDefined(input.State)) throw new ArgumentException("Geçersiz lisans durumu.");
        var reason = input.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500) throw new ArgumentException("Değişiklik nedeni 1–500 karakter olmalıdır.");
        if (input.ExpectedRevision < 0 || input.ExpectedRevision == long.MaxValue) throw new ArgumentException("Geçersiz lisans sürümü.");
        var actorName = string.IsNullOrEmpty(actorId) || actorId.Length > 450 ? null
            : await db.Users.Where(u => u.Id == actorId).Select(u => u.Email ?? u.UserName ?? u.Id).SingleOrDefaultAsync(ct);
        if (actorName == null)
            throw new UnauthorizedAccessException("Lisans değişikliği için geçerli kullanıcı gerekir.");
        await using var tx = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            if (db.Database.IsNpgsql())
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})",
                    new object[] { AdvisoryLockKey.From($"IVA.Subscription:{id:N}") }, ct);
            if (!await db.Tenants.AnyAsync(t => t.Id == id, ct)) throw new InvalidOperationException("Otel bulunamadı.");
            var current = await db.TenantSubscriptions.SingleOrDefaultAsync(s => s.HotelId == id, ct);
            if (current != null) await db.Entry(current).ReloadAsync(ct);
            if ((current?.Revision ?? 0) != input.ExpectedRevision)
                throw new InvalidOperationException("Lisans başka bir işlemde değişmiş. Sayfayı yenileyip tekrar deneyin.");
            var before = current == null ? null : JsonSerializer.Serialize(current);
            if (current == null)
            {
                current = new TenantSubscription { HotelId = id };
                db.TenantSubscriptions.Add(current);
            }
            current.PeriodStart = input.PeriodStart;
            current.PeriodEnd = input.PeriodEnd;
            current.Fee = input.Fee;
            current.State = input.State;
            current.Revision = input.ExpectedRevision + 1;
            current.UpdatedAtUtc = Clock.GetUtcNow().UtcDateTime;
            db.TenantSubscriptionChanges.Add(new TenantSubscriptionChange
            {
                HotelId = id, Revision = current.Revision, ActorUserId = actorId,
                ActorName = actorName,
                ChangedAtUtc = current.UpdatedAtUtc, Reason = reason,
                BeforeJson = before, AfterJson = JsonSerializer.Serialize(current)
            });
            await db.SaveChangesAsync(ct);
            if (tx != null) await tx.CommitAsync(ct);
        }
        catch { if (tx != null) await tx.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
    }

    // A dedicated, non-pooled connection keeps a shared gate for an entire panel mutation.
    // Closing it releases the session lock even on cancellation; it never joins the action's transactions.
    // Platform changes take the exclusive transaction gate above and wait for earlier panel writes.
    public async Task<IAsyncDisposable?> AcquirePanelWriteLeaseAsync(Guid id, CancellationToken ct = default)
    {
        if (db.CurrentTenantId != id || id == Guid.Empty) throw new UnauthorizedAccessException();
        if (!db.Database.IsNpgsql()) return null;
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
            { Pooling = false, Enlist = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_advisory_lock_shared(@key)";
            command.Parameters.AddWithValue("key", AdvisoryLockKey.From($"IVA.Subscription:{id:N}"));
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    public static void ValidateWrites(ApplicationDbContext context)
    {
        // The caller has already detected changes and normalized tenant IDs. Another DetectChanges
        // here could fix up an incompletely scoped room graph and makes large imports needlessly expensive.
        var detect = context.ChangeTracker.AutoDetectChangesEnabled;
        try
        {
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            foreach (var entry in context.ChangeTracker.Entries())
            {
                if (entry.Entity is not (TenantSubscription or TenantSubscriptionChange)
                    || entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
                if (context.CurrentTenantId != Guid.Empty)
                    throw new UnauthorizedAccessException("Otel kapsamından platform lisans verisi değiştirilemez.");
                if (entry.Entity is TenantSubscriptionChange && entry.State != EntityState.Added)
                    throw new InvalidOperationException("Lisans değişiklik geçmişi değiştirilemez veya silinemez.");
                if (entry.Entity is TenantSubscription && entry.State == EntityState.Deleted)
                    throw new InvalidOperationException("Tanımlanmış lisans silinemez; durumunu güncelleyin.");
            }
        }
        finally { context.ChangeTracker.AutoDetectChangesEnabled = detect; }
    }
}
