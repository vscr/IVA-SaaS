using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

// Queues the hotel's own admin emails for a Channex outage notice. The queue rows themselves are the durable
// limit: one row per notice per 24 hours (idempotency key per notice + sequence), shared by worker restarts and
// every app instance. Delivery runs later in the same tenant's outbox scope with that tenant's SMTP, so a slow or
// failing mail server never holds the Channex lock or fails the cycle.
public static class ChannexOutageMail
{
    public static readonly TimeSpan ReminderInterval = TimeSpan.FromHours(24);

    public static string OutageKeyPrefix(int noticeId) => $"channex-outage:{noticeId}:";
    public static string RecoveryKey(int noticeId) => $"channex-recovered:{noticeId}";

    // Only a plain category reaches the email; raw errors may carry HTTP codes or Channex validation details.
    public static ChannexOutageCause Classify(string? reason) =>
        string.IsNullOrEmpty(reason) ? ChannexOutageCause.Other
        : reason.Contains(ChannexCycleHealth.ApiKeyError, StringComparison.Ordinal) ? ChannexOutageCause.ApiKey
        : reason.StartsWith(ChannexCycleHealth.TimeoutError, StringComparison.Ordinal) ? ChannexOutageCause.Timeout
        : reason.StartsWith(ChannexCycleHealth.ConnectionError, StringComparison.Ordinal) ? ChannexOutageCause.Connection
        : ChannexOutageCause.Other;

    /// <summary>The outage reached (or is still at) the Error stage: first email, or a reminder once 24 hours
    /// passed since the last queued one. Never throws; the caller holds the tenant's Channex lock.</summary>
    public static async Task QueueOutageAsync(ApplicationDbContext db, ChannelSyncIssue notice, ChannexOutage outage,
        DateTime nowUtc, ILogger? logger, CancellationToken ct)
    {
        try
        {
            var prefix = OutageKeyPrefix(notice.Id);
            var queued = await OutageRows(db, prefix).Select(x => x.CreatedAt).ToListAsync(ct);
            if (queued.Count > 0 && queued.Max() > nowUtc - ReminderInterval) return;
            var stage = queued.Count == 0 ? ChannexOutageMailStage.Down : ChannexOutageMailStage.StillDown;
            await EnqueueAsync(db, prefix + queued.Count,
                new ChannexOutagePayload(notice.Id, stage, Classify(outage.Reason), outage.SinceUtc), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Forget(db, logger, ex);
        }
    }

    /// <summary>The notice was resolved. Queue the recovery email only if an outage email was queued for it;
    /// delivery sends it only if one of those really left. Never throws.</summary>
    public static async Task QueueRecoveryAsync(ApplicationDbContext db, ChannelSyncIssue notice, DateTime sinceUtc,
        ILogger? logger, CancellationToken ct)
    {
        try
        {
            if (!await OutageRows(db, OutageKeyPrefix(notice.Id)).AnyAsync(ct)) return;
            await EnqueueAsync(db, RecoveryKey(notice.Id),
                new ChannexOutagePayload(notice.Id, ChannexOutageMailStage.Recovered, ChannexOutageCause.Other, sinceUtc), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Forget(db, logger, ex);
        }
    }

    /// <summary>True when an outage email for this notice was really sent (not only queued or skipped).</summary>
    public static Task<bool> OutageMailSentAsync(ApplicationDbContext db, int noticeId, CancellationToken ct = default) =>
        OutageRows(db, OutageKeyPrefix(noticeId)).AnyAsync(x => x.Status == NotificationOutboxStatus.Completed
            && x.LastError == null, ct);

    private static IQueryable<NotificationOutbox> OutageRows(ApplicationDbContext db, string prefix) =>
        db.NotificationOutbox.AsNoTracking().Where(x => x.Kind == NotificationOutboxKind.ChannexOutage
            && x.IdempotencyKey.StartsWith(prefix));

    private static Task EnqueueAsync(ApplicationDbContext db, string key, ChannexOutagePayload payload, CancellationToken ct) =>
        new NotificationOutboxService(db).EnqueueAndSaveAsync(NotificationOutboxKind.ChannexOutage, key, payload, ct);

    private static void Forget(ApplicationDbContext db, ILogger? logger, Exception ex)
    {
        // A failed enqueue must not leave a row behind for the cycle's next SaveChanges.
        foreach (var entry in db.ChangeTracker.Entries<NotificationOutbox>().Where(e => e.State == EntityState.Added).ToList())
            entry.State = EntityState.Detached;
        logger?.LogWarning("Channex kesinti e-postası kuyruğa alınamadı ({FailureType}).", ex.GetType().Name);
    }
}
