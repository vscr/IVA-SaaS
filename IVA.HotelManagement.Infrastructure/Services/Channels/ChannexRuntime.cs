using System.Globalization;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed class ChannexRuntime(ApplicationDbContext db, ChannexSyncService sync, ChannexBookingService bookings,
    ChannexStagingClient client, IChannexRuntimeGuard guard, ILogger<ChannexRuntime>? logger = null)
{
    // For admin operations that already own the lock. Never acquire another lock inside this guard.
    public Task EnsureActiveUnderLockAsync(CancellationToken ct) => guard.EnsureActiveAsync(sync.Options, ct);

    public async Task<string?> RunAsync(CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(ct);
        await EnsureActiveUnderLockAsync(ct);
        var connection = await sync.PrepareRuntimeConnectionAsync(ct);
        string? failure;
        try
        {
            await sync.VerifyConnectionPropertyAsync(connection, ct);
            var parsed = await ReceiveBookingsCoreAsync(connection, ct);
            // Processing a revision can clear the tracker, so reacquire the tracked connection before stamping health.
            connection = await sync.ConnectionAsync(ct);
            var pendingRevision = await db.ChannelBookingRevisions.Where(r => r.ChannelConnectionId == connection.Id
                    && r.ProtectedPayload != null && (r.ProcessedAt == null || r.AcknowledgedAt == null))
                .OrderByDescending(r => r.LastError != null && r.LastError.Contains(ChannexCycleHealth.ApiKeyError))
                .Select(r => new { r.LastError }).FirstOrDefaultAsync(ct);
            var feedFailure = pendingRevision?.LastError?.Contains(ChannexCycleHealth.ApiKeyError, StringComparison.Ordinal) == true
                ? ChannexCycleHealth.ApiKeyError : !parsed || pendingRevision != null ? ChannexCycleHealth.FeedError : null;

            // OTA'da satılan IVA planlarının eksik Channex karşılıkları (yalnız veritabanında iş varsa uzak çağrı). Hatası
            // uyarıya yazılır; Standart fiyat/stok gönderimini durdurmaz.
            try { await sync.ReconcileSoldRatePlansAsync(connection, automatic: true, ct); }
            catch (Exception ex) when (ex is ChannexStagingException { IsLockBusy: false } or HttpRequestException)
            {
                logger?.LogWarning("Channex satılan fiyat planı eşlemesi tamamlanamadı: {Reason}",
                    ex is ChannexStagingException ? ex.Message : ex.GetType().Name);
            }
            // Plan first so an OBP sale hold is durable before any previously queued positive stock can leave.
            await sync.PlanChangesAsync(connection, ct);
            var sendFailure = await sync.SendPendingAsync(connection, ct);
            var readbackFailure = await sync.RunReadbackStageAsync(connection, ct);
            // Releasing a sale hold reconciles with fresh database rows and may detach the connection.
            if (db.Entry(connection).State == EntityState.Detached)
                connection = await db.ChannelConnections.SingleAsync(c => c.Id == connection.Id, ct);
            var state = await sync.StateAsync(connection.Id, ct);
            // A failed readback remains a failure during its retry window, even if today's feed and sends work.
            if (state.LastReadbackStatus == "failed")
                readbackFailure ??= state.LastReadbackError ?? "Channex geri okuması doğrulanamadı.";
            failure = feedFailure == ChannexCycleHealth.ApiKeyError || sendFailure == ChannexCycleHealth.ApiKeyError
                || readbackFailure?.Contains(ChannexCycleHealth.ApiKeyError, StringComparison.Ordinal) == true
                ? ChannexCycleHealth.ApiKeyError : feedFailure ?? sendFailure ?? readbackFailure;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await ChannexCycleHealth.RecordFailureAsync(db, connection.Id, ChannexCycleHealth.TimeoutError, logger, ct);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DbUpdateException
            && ex is not ChannexStagingException { IsSetupIncomplete: true } and not ChannexStagingException { IsLockBusy: true })
        {
            failure = ex switch
            {
                ChannexStagingException channex => channex.Message,
                HttpRequestException => ChannexCycleHealth.ConnectionError,
                _ => $"Channex senkronizasyon turu tamamlanamadı ({ex.GetType().Name})."
            };
        }

        if (failure != null)
            await ChannexCycleHealth.RecordFailureAsync(db, connection.Id, failure, logger, ct);
        else if (await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == connection.Id && j.Status != ChannelSyncStatus.Completed, ct))
        {
            // Debounced/rate-limited work is normal, but is not a completed cycle and must not clear a prior outage.
            if (connection.LastError is { } previousError)
                await ChannexCycleHealth.RecordFailureAsync(db, connection.Id, previousError, logger, ct);
            else
            {
                connection.LastSyncAttemptAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }
        else
            await ChannexCycleHealth.RecordSuccessAsync(db, connection, logger, ct);
        return failure;
    }

    public async Task ReceiveBookingWebhookAsync(Func<CancellationToken, Task<bool>> canProcessAfterLock,
        CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(ct);
        if (!await canProcessAfterLock(ct)) return;
        await EnsureActiveUnderLockAsync(ct);
        await ReceiveBookingsCoreAsync(await sync.ConnectionAsync(ct), ct);
    }

    private async Task<bool> ReceiveBookingsCoreAsync(ChannelConnection connection, CancellationToken ct)
    {
        var state = await sync.StateAsync(connection.Id, ct);
        if (state.LastFeedPollAt != null && state.LastFeedPollAt < DateTime.UtcNow.AddMinutes(-25))
            await bookings.IssueAsync(connection.Id, "feed_gap", "feed", "Rezervasyon akışı 25 dakikadan uzun süre kontrol edilememiş. Kesinti başlangıcından manuel kurtarma çalıştırın.", ct);
        var retryIds = await db.ChannelBookingRevisions.Where(r => r.ChannelConnectionId == connection.Id
                && (r.AcknowledgedAt == null || r.ProcessedAt == null) && r.ProtectedPayload != null)
            .OrderBy(r => r.ReceivedAt).ThenBy(r => r.Id)
            .Select(r => r.Id).ToListAsync(ct);
        foreach (var id in retryIds)
        {
            try { await bookings.RetryAsync(id, sync.Options, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ChangeTracker.Clear();
                var failed = await db.ChannelBookingRevisions.SingleAsync(r => r.Id == id, ct);
                failed.AttemptCount++;
                failed.LastError = "Saklanan revizyon okunamadı. Veri koruma anahtarlarını ve gelen kutusu kaydını kontrol edin.";
                await db.SaveChangesAsync(ct);
                await bookings.IssueAsync(connection.Id, "booking_error", failed.ExternalRevisionId, failed.LastError, ct);
            }
        }
        var parsed = await bookings.PollAsync(connection, sync.Options, ct);
        // A failed revision may clear the tracker, so reload state before updating progress.
        state = await sync.StateAsync(connection.Id, ct);
        state.LastFeedPollAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return parsed;
    }

    public async Task<IReadOnlyList<string>> DoctorAsync(CancellationToken ct) => (await DoctorReportAsync(ct)).Errors;

    /// <summary>Doctor with the read-back verdict kept separate: a partial read-back (some occupancy prices not
    /// visible) is not an error, but it is never reported as fully verified.</summary>
    public async Task<ChannexDoctorReport> DoctorReportAsync(CancellationToken ct)
    {
        await using var gate = db.Database.IsRelational() ? new ChannexDatabaseLock(db) : null;
        if (gate != null) await gate.AcquireAsync(ct);
        await EnsureActiveUnderLockAsync(ct);
        var errors = new List<string>();
        var connection = await sync.ConnectionAsync(ct);
        var readback = await sync.VerifyDetailedAsync(connection, ct);
        if (readback.Status == ChannexReadbackStatus.Failed && readback.Summary != null) errors.Add(readback.Summary);
        var feed = await client.SendAsync(sync.Options.Environment, HttpMethod.Get, $"booking_revisions/feed?filter[property_id]={Guid.Parse(sync.Options.PropertyId):D}", sync.Options.ApiKey, null, ct);
        if (feed.GetProperty("meta").GetProperty("total").GetInt32() > 0) errors.Add("Channex'te alınmayı bekleyen revizyonlar var.");
        var state = await sync.StateAsync(connection.Id, ct);
        if (state.LastFeedPollAt == null || state.LastFeedPollAt < DateTime.UtcNow.AddMinutes(-5)) errors.Add("Rezervasyon akışı son 5 dakikada işlenmemiş.");
        if (await db.ChannelSyncOutbox.AnyAsync(j => j.ChannelConnectionId == connection.Id && j.Status != ChannelSyncStatus.Completed, ct)) errors.Add("Gönderim kuyruğu boş değil.");
        if (await db.ChannelBookingRevisions.AnyAsync(r => r.ChannelConnectionId == connection.Id
            && (r.AcknowledgedAt == null || r.ProcessedAt == null || r.RequiresReview), ct))
            errors.Add("Gelen kutusunda bekleyen/inceleme gerektiren kayıtlar var.");
        if (await db.ChannelSyncIssues.AnyAsync(i => i.ChannelConnectionId == connection.Id && !i.IsResolved, ct)) errors.Add("Çözülmemiş senkronizasyon uyarıları var.");
        return new ChannexDoctorReport(errors, readback);
    }

    public async Task<ChannexRecoveryResult> RecoverAsync(DateTimeOffset outageStart, CancellationToken ct)
    {
        if (outageStart > DateTimeOffset.UtcNow || outageStart < DateTimeOffset.UtcNow.AddDays(-30))
            throw new ChannexStagingException("Kurtarma başlangıcı son 30 gün içinde olmalıdır.");
        await using var gate = new ChannexDatabaseLock(db);
        await gate.AcquireAsync(ct);
        await EnsureActiveUnderLockAsync(ct);
        var connection = await sync.ConnectionAsync(ct);
        var beforeCount = await db.ChannelBookingRevisions.CountAsync(r => r.ChannelConnectionId == connection.Id, ct);
        // Bookings list exposes only the latest revision of each booking. Scan revision history so a
        // modification/cancellation of a booking created before the outage is recovered as well.
        var found = new List<(DateTimeOffset ReceivedAt, string Id, JsonElement Data)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= 100; page++)
        {
            var response = await client.SendAsync(sync.Options.Environment, HttpMethod.Get,
                $"booking_revisions?pagination[page]={page}&pagination[limit]=100", sync.Options.ApiKey, null, ct);
            foreach (var item in response.GetProperty("data").EnumerateArray())
            {
                var attributes = item.GetProperty("attributes");
                if (!string.Equals(attributes.GetProperty("property_id").GetString(), sync.Options.PropertyId,
                        StringComparison.OrdinalIgnoreCase)) continue;
                var inserted = attributes.GetProperty("inserted_at").GetString();
                if (!DateTimeOffset.TryParse(inserted, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var receivedAt))
                    throw new ChannexStagingException("Channex revizyon tarihi okunamadı; kurtarma durduruldu.");
                var id = item.GetProperty("id").GetString()
                    ?? throw new ChannexStagingException("Channex revizyon kimliği okunamadı; kurtarma durduruldu.");
                if (receivedAt >= outageStart && seen.Add(id)) found.Add((receivedAt, id, item.Clone()));
            }
            var meta = response.GetProperty("meta");
            var limit = meta.GetProperty("limit").GetInt32();
            if (limit <= 0) throw new ChannexStagingException("Channex revizyon sayfalaması geçersiz; kurtarma durduruldu.");
            if (page * limit >= meta.GetProperty("total").GetInt32())
            {
                foreach (var revision in found.OrderBy(r => r.ReceivedAt).ThenBy(r => r.Id))
                    await bookings.ReceiveAsync(connection.Id, ChannexBookingData.Parse(revision.Data), sync.Options, ct);
                var afterCount = await db.ChannelBookingRevisions.CountAsync(r => r.ChannelConnectionId == connection.Id, ct);
                return new ChannexRecoveryResult(found.Count, afterCount - beforeCount);
            }
        }
        throw new ChannexStagingException("Kurtarma revizyon sayfa sınırına ulaştı; Channex geçmişini manuel inceleyin.");
    }
}

public sealed record ChannexDoctorReport(IReadOnlyList<string> Errors, ChannexReadbackResult Readback);
public sealed record ChannexRecoveryResult(int SelectedRevisions, int NewInboxRows);
