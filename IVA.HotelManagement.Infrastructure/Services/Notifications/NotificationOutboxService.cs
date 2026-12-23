using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Notifications;

// Producers enqueue notifications durably. TenantId is stamped by the DbContext write guard.
public sealed class NotificationOutboxService(ApplicationDbContext db)
{
    // Transactional producers: adds a tracked row so the caller's own SaveChanges persists it atomically
    // with the domain change (e.g. payment credit + confirmation enqueue commit together, or not at all).
    public void Enqueue(NotificationOutboxKind kind, string idempotencyKey, object? payload = null)
        => db.NotificationOutbox.Add(Build(kind, idempotencyKey, payload));

    // Standalone producers: add + save. A duplicate idempotency key means it is already queued
    // (e.g. another instance enqueued the same daily reminder) and returns false without throwing.
    public async Task<bool> EnqueueAndSaveAsync(NotificationOutboxKind kind, string idempotencyKey, object? payload, CancellationToken ct)
    {
        // Pre-check (tenant-filtered) avoids attempting a duplicate-key insert at all — the common case
        // when the same daily reminder was already queued. The catch below still covers the concurrent race.
        if (await db.NotificationOutbox.AnyAsync(x => x.IdempotencyKey == idempotencyKey, ct))
            return false;

        db.NotificationOutbox.Add(Build(kind, idempotencyKey, payload));
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private static NotificationOutbox Build(NotificationOutboxKind kind, string idempotencyKey, object? payload) => new()
    {
        Kind = kind,
        IdempotencyKey = idempotencyKey,
        PayloadJson = payload is null ? null : JsonSerializer.Serialize(payload),
        Status = NotificationOutboxStatus.Pending,
        AvailableAt = DateTime.UtcNow
    };

    // PostgreSQL unique-violation SQLSTATE is 23505 (Npgsql surfaces it as PostgresException).
    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is Npgsql.PostgresException { SqlState: "23505" };
}
