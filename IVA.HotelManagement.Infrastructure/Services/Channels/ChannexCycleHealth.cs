using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed record ChannexOutage(DateTime SinceUtc, string Reason);
public sealed record ChannexConnectionOutage(Guid TenantId, string ApiBaseUrl, DateTime SinceUtc, string Reason);

public static class ChannexCycleHealth
{
    public const string OutageIssueType = "cycle_outage";
    public const string ApiKeyError = "Channex API anahtarı geçersiz veya yetkisi kaldırılmış. Platformdan yeni anahtar girin.";
    internal const string FeedError = "Channex rezervasyon akışındaki bazı revizyonlar işlenemedi veya ACK bekliyor.";
    internal const string TimeoutError = "Channex zamanında yanıt vermedi (zaman aşımı).";
    internal const string ConnectionError = "Channex API bağlantısı kurulamadı.";
    private static readonly TimeSpan OutageThreshold = TimeSpan.FromMinutes(30);

    public static ChannexOutage? GetOutage(DateTime? lastSuccess, DateTime? firstFailure, string? lastError, DateTime now)
    {
        var since = lastSuccess ?? firstFailure;
        return !string.IsNullOrWhiteSpace(lastError) && since is { } start && start <= now - OutageThreshold
            ? new ChannexOutage(start, lastError) : null;
    }

    public static IQueryable<ChannexConnectionOutage> QueryOutages(IQueryable<ChannelConnection> connections, DateTime now)
    {
        var cutoff = now - OutageThreshold;
        return from connection in connections
               where connection.LastError != null && connection.LastError != ""
               let since = connection.LastSuccessfulSyncAt ?? connection.SyncIssues
                   .Where(i => i.IssueType == OutageIssueType && !i.IsResolved).Min(i => (DateTime?)i.CreatedAt)
               where since <= cutoff
               select new ChannexConnectionOutage(connection.TenantId, connection.ApiBaseUrl, since!.Value, connection.LastError!);
    }

    // The caller holds the tenant's Channex lock. Keep the notice in the existing issue table so
    // worker restarts, manual cycles and other app instances share the same hourly limit.
    // Admin emails are queued at the same moments (first Error, then at most every 24 hours; see ChannexOutageMail).
    public static async Task RecordFailureAsync(ApplicationDbContext db, int connectionId, string reason,
        ILogger? logger, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        var connection = await db.ChannelConnections.SingleAsync(c => c.Id == connectionId, ct);
        var notice = await OpenNoticeAsync(db, connectionId, ct);
        var now = DateTime.UtcNow;
        connection.LastSyncAttemptAt = now;
        connection.LastError = reason.Length <= 1900 ? reason : reason[..1900];
        var outage = GetOutage(connection.LastSuccessfulSyncAt, notice?.CreatedAt ?? now, connection.LastError, now);
        var log = outage != null && (notice == null || notice.Severity != ChannelSyncIssueSeverity.Error
            || (notice.UpdatedAt ?? notice.CreatedAt) <= now.AddHours(-1));
        if (notice == null)
        {
            notice = new ChannelSyncIssue { ChannelConnectionId = connectionId, IssueType = OutageIssueType,
                Severity = ChannelSyncIssueSeverity.Warning, Message = connection.LastError };
            db.ChannelSyncIssues.Add(notice);
        }
        if (log && logger != null)
        {
            notice.Severity = ChannelSyncIssueSeverity.Error;
            notice.Message = connection.LastError;
            notice.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        if (log)
            logger?.LogError("Channex outage: {TenantId}, {Since}, {Reason}", connection.TenantId, outage!.SinceUtc, outage.Reason);
        if (log && logger != null)
            await ChannexOutageMail.QueueOutageAsync(db, notice, outage!, now, logger, ct);
    }

    public static async Task RecordSuccessAsync(ApplicationDbContext db, ChannelConnection connection,
        ILogger? logger, CancellationToken ct)
    {
        var notice = await OpenNoticeAsync(db, connection.Id, ct);
        var now = DateTime.UtcNow;
        var outageSince = connection.LastSuccessfulSyncAt ?? notice?.CreatedAt ?? now;
        connection.LastSyncAttemptAt = now;
        connection.LastSuccessfulSyncAt = now;
        connection.LastError = null;
        if (notice != null)
        {
            notice.IsResolved = true;
            notice.ResolvedAt = now;
        }
        await db.SaveChangesAsync(ct);
        if (notice?.Severity == ChannelSyncIssueSeverity.Error)
            logger?.LogInformation("Channex recovered: {TenantId}", connection.TenantId);
        if (notice != null)
            await ChannexOutageMail.QueueRecoveryAsync(db, notice, outageSince, logger, ct);
    }

    private static Task<ChannelSyncIssue?> OpenNoticeAsync(ApplicationDbContext db, int connectionId, CancellationToken ct) =>
        db.ChannelSyncIssues.SingleOrDefaultAsync(i => i.ChannelConnectionId == connectionId
            && i.IssueType == OutageIssueType && !i.IsResolved, ct);
}
