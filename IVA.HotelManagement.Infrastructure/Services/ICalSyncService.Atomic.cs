using Ical.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services;

public partial class ICalSyncService
{
    private sealed record FeedRange(string Uid, DateTime Start, DateTime End, string Description);
    private sealed record ChangedRange(DateTime Start, DateTime End);
    private sealed record ReservationNotice(Reservation Reservation, bool Cancelled);

    private async Task<string?> AtomicAirbnbAsync(ApplicationDbContext db, HttpClient client,
        IReservationNotificationService notifications, int roomId, string roomCode, string url, int months,
        CancellationToken ct)
    {
        if (await LegacyAirbnbReservations(db).AnyAsync(r => r.RoomId == roomId, ct))
            return "Eski kayıtların iCal sahipliği doğrulanmalı; oda atlandı. İnceleme listesine bakın.";
        var content = await client.GetStringAsync(url, ct);
        if (!TryReadFeed(content, out var calendar, out var error)) return error;
        var reserved = new List<FeedRange>();
        var blocks = new List<FeedRange>();
        foreach (var e in calendar.Events.DistinctBy(e => e.Uid))
        {
            var range = new FeedRange(e.Uid, e.DtStart.AsSystemLocal.Date, e.DtEnd.AsSystemLocal.Date, e.Description ?? "");
            if (e.Summary?.Contains("Not available", StringComparison.OrdinalIgnoreCase) == true)
            {
                if (range.End > DateTime.Today) blocks.Add(range);
            }
            else if (e.Summary?.Equals("Reserved", StringComparison.OrdinalIgnoreCase) == true
                && range.Start >= DateTime.Today && range.Start <= DateTime.Today.AddMonths(months))
                reserved.Add(range);
        }

        var notices = new List<ReservationNotice>();
        var changes = new List<ChangedRange>();
        string? warning;
        try
        {
            warning = await RunAuthorizedFeedAsync(db, "airbnb", roomId, roomCode, url, async () =>
            {
                // All ownership decisions are repeated after the room lock is acquired.
                if (await LegacyAirbnbReservations(db).AnyAsync(r => r.RoomId == roomId, ct))
                    return "Eski kayıtların iCal sahipliği doğrulanmalı; oda atlandı. İnceleme listesine bakın.";
                var incomingIds = reserved.Select(r => r.Uid).Concat(blocks.Select(b => b.Uid)).ToList();
                var foreignUids = await db.Reservations.Where(r => r.TenantId == db.CurrentTenantId && r.RoomId == roomId
                        && r.ImportOwner != AirbnbImportOwner && r.ExternalId != null && incomingIds.Contains(r.ExternalId))
                    .Select(r => r.ExternalId!).Distinct().ToListAsync(ct);
                if (foreignUids.Count > 0)
                {
                    foreach (var uid in foreignUids)
                    {
                        var range = reserved.Concat(blocks).First(r => r.Uid == uid);
                        await SetIssueAsync(db, roomId, "Airbnb reservation", range,
                            "Feed UID'si sahip olunmayan rezervasyonla eşleşiyor; sahiplik incelenmeli.", ct);
                    }
                    await db.SaveChangesAsync(ct);
                    return "Feed UID'si sahip olunmayan bir kayıtla eşleşiyor; oda inceleme için atlandı.";
                }

                var owned = await db.Reservations.Where(r => r.TenantId == db.CurrentTenantId && r.RoomId == roomId
                    && r.ImportOwner == AirbnbImportOwner && r.ExternalId != null).ToListAsync(ct);
                var incomingBlockIds = blocks.Select(b => b.Uid).ToList();
                var conflicts = 0;
                var incomingReservationIds = reserved.Select(r => r.Uid).ToHashSet();
                var staleOwnedIds = new List<int>();
                if (reserved.Count == 0 && owned.Any(r => r.Status == ReservationStatus.Confirmed
                    && r.CheckInDate >= DateTime.Today))
                {
                    conflicts++;
                    foreach (var held in owned.Where(r => r.Status == ReservationStatus.Confirmed
                        && r.CheckInDate >= DateTime.Today && r.ExternalId != null))
                        await SetIssueAsync(db, roomId, "Airbnb reservation",
                            new FeedRange(held.ExternalId!, held.CheckInDate, held.CheckOutDate, ""),
                            "Feed'de Reserved event yok; iptal güvenlik nedeniyle bekletildi.", ct);
                }
                else
                {
                    foreach (var gone in owned.Where(r => r.Status == ReservationStatus.Confirmed
                        && r.CheckInDate >= DateTime.Today && !incomingReservationIds.Contains(r.ExternalId!)))
                    {
                        staleOwnedIds.Add(gone.Id);
                        changes.Add(new(gone.CheckInDate, gone.CheckOutDate));
                        gone.Status = ReservationStatus.Cancelled;
                        notices.Add(new(gone, true));
                        await ResolveIssueAsync(db, roomId, "Airbnb reservation", gone.ExternalId!, ct);
                    }
                }
                foreach (var range in reserved)
                {
                    var current = owned.FirstOrDefault(r => r.ExternalId == range.Uid);
                    var collision = await db.Reservations.AnyAsync(r => r.TenantId == db.CurrentTenantId
                        && r.RoomId == roomId && r.Id != (current == null ? 0 : current.Id)
                        && !staleOwnedIds.Contains(r.Id)
                        && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow && r.CheckInDate < range.End
                        && r.CheckOutDate > range.Start, ct)
                        || await db.BlockedDates.AnyAsync(b => b.TenantId == db.CurrentTenantId
                            && b.RoomId == roomId && b.StartDate < range.End && b.EndDate > range.Start
                            && !(b.Source == "Airbnb" && b.ExternalId != null
                                && (!incomingBlockIds.Contains(b.ExternalId) || b.ExternalId == range.Uid)), ct);
                    // Also account for inserts in this transaction, which are not yet in the database.
                    collision |= owned.Any(r => r != current && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                        && r.CheckInDate < range.End && r.CheckOutDate > range.Start);
                    if (collision)
                    {
                        conflicts++;
                        await SetIssueAsync(db, roomId, "Airbnb reservation", range, "Rezervasyon tarihleri dolu; kayıt yeniden incelenmeli.", ct);
                        continue;
                    }
                    await ResolveIssueAsync(db, roomId, "Airbnb reservation", range.Uid, ct);
                    if (current == null)
                    {
                        current = new Reservation
                        {
                            TenantId = db.CurrentTenantId, RoomId = roomId, CheckInDate = range.Start,
                            CheckOutDate = range.End, GuestName = "Airbnb Rezervasyonu", GuestPhone = "",
                            GuestEmail = "", GuestCount = 1, Source = ReservationSources.Airbnb,
                            PaymentMethod = PaymentMethods.AirbnbPayment, Status = ReservationStatus.Confirmed,
                            Currency = "TL", TotalPrice = 0, PaidAmount = 0, ExternalId = range.Uid,
                            ImportOwner = AirbnbImportOwner, Notes = "Airbnb üzerinden otomatik senkronize edildi."
                        };
                        db.Reservations.Add(current);
                        owned.Add(current);
                        notices.Add(new(current, false));
                        changes.Add(new(range.Start, range.End));
                    }
                    else if (current.Status == ReservationStatus.NoShow)
                    {
                        conflicts++;
                        await SetIssueAsync(db, roomId, "Airbnb reservation", range,
                            "Gelmedi işaretli rezervasyon iCal ile yeniden etkinleştirilmedi; yönetici incelemesi gerekir.", ct);
                    }
                    else if (current.CheckInDate != range.Start || current.CheckOutDate != range.End
                        || current.Status == ReservationStatus.Cancelled)
                    {
                        changes.Add(new(current.CheckInDate, current.CheckOutDate));
                        changes.Add(new(range.Start, range.End));
                        current.CheckInDate = range.Start;
                        current.CheckOutDate = range.End;
                        current.Status = ReservationStatus.Confirmed;
                        notices.Add(new(current, false));
                    }
                }

                if (reserved.Count > 0 || !owned.Any(r => r.Status == ReservationStatus.Confirmed
                    && r.CheckInDate >= DateTime.Today))
                    foreach (var staleIssue in await db.ICalSyncIssues.Where(i => i.TenantId == db.CurrentTenantId
                        && i.RoomId == roomId && i.Source == "Airbnb reservation" && !i.IsResolved
                        && !incomingReservationIds.Contains(i.ExternalId)).ToListAsync(ct))
                        staleIssue.IsResolved = true;

                conflicts += await ReconcileBlocksAsync(db, roomId, "Airbnb", blocks, changes, ct,
                    ignoredReservationIds: staleOwnedIds);
                await db.SaveChangesAsync(ct);
                return conflicts > 0 ? $"{conflicts} kayıt çakışma/boş feed nedeniyle incelemeye bırakıldı." : null;
            }, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        await AfterCommitAsync(roomId, changes, notices, notifications, ct);
        return warning;
    }

    private async Task<string?> AtomicBookingAsync(ApplicationDbContext db, HttpClient client,
        IReservationNotificationService notifications, Dictionary<string, string?> settings,
        int roomId, string roomCode, string roomName, string url, int months, CancellationToken ct)
    {
        var content = await client.GetStringAsync(url, ct);
        if (!TryReadFeed(content, out var calendar, out var error)) return error;
        var blocks = calendar.Events.DistinctBy(e => e.Uid).Select(e => new FeedRange(e.Uid, e.DtStart.AsSystemLocal.Date,
            e.DtEnd.AsSystemLocal.Date, ""))
            .Where(r => r.End > DateTime.Today && r.Start <= DateTime.Today.AddMonths(months)).ToList();
        var changes = new List<ChangedRange>();
        var created = new List<FeedRange>();
        string? warning;
        try
        {
            warning = await RunAuthorizedFeedAsync(db, "booking", roomId, roomCode, url, async () =>
            {
                var count = await ReconcileBlocksAsync(db, roomId, "Booking", blocks, changes, ct, created);
                await db.SaveChangesAsync(ct);
                return count > 0 ? $"{count} blok çakışması incelemeye bırakıldı." : null;
            }, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
        await AfterCommitAsync(roomId, changes, [], notifications, ct);
        // Bağlantı kökü platformdaki otel adresi (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); adres yoksa e-postada "Rezervasyon Ekle" düğmesi çıkmaz.
        string? baseUrl = null;
        if (created.Count > 0 && _serviceProvider.GetService<ITenantSiteAddress>() is { } siteAddress)
            baseUrl = await siteAddress.GetBaseUrlAsync(ct);
        foreach (var range in created)
        {
            try
            {
                var addUrl = baseUrl == null ? ""
                    : $"{baseUrl}/Admin/ReservationManagement/Create?roomId={roomId}&checkIn={range.Start:yyyy-MM-dd}&checkOut={range.End:yyyy-MM-dd}";
                await notifications.NotifyBookingBlockedDateAsync(roomCode, roomName, range.Start, range.End, addUrl);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Booking blok bildirimi gönderilemedi: {RoomCode} {Uid}", roomCode, range.Uid);
            }
        }
        return warning;
    }

    private static bool TryReadFeed(string content, out Calendar calendar, out string? error)
    {
        calendar = null!;
        error = null;
        if (string.IsNullOrWhiteSpace(content) || !content.Contains("BEGIN:VCALENDAR") || !HasEventUids(content))
        {
            error = "Boş/geçersiz feed veya eksik UID; oda atlandı.";
            return false;
        }
        try { calendar = Calendar.Load(content); }
        catch { error = "iCal parse hatası; oda atlandı."; return false; }
        if (calendar.Events.Any(e => e.DtStart == null || e.DtEnd == null
            || e.DtEnd.AsSystemLocal.Date <= e.DtStart.AsSystemLocal.Date
            || string.IsNullOrWhiteSpace(e.Uid) || e.Uid.Length > 500)
            || calendar.Events.GroupBy(e => e.Uid).Any(g => g.Skip(1).Any(e =>
                e.DtStart.AsSystemLocal.Date != g.First().DtStart.AsSystemLocal.Date
                || e.DtEnd.AsSystemLocal.Date != g.First().DtEnd.AsSystemLocal.Date
                || e.Summary != g.First().Summary || e.Description != g.First().Description)))
        {
            error = "Geçersiz veya yinelenen event UID; oda atlandı.";
            return false;
        }
        return true;
    }

    private async Task<string?> RunAuthorizedFeedAsync(ApplicationDbContext db, string channel,
        int roomId, string roomCode, string url, Func<Task<string?>> work, CancellationToken ct)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct) : null;
        if (!await ChannelSourceGuard.IcalMayWriteAsync(db, ct))
            return "Channex kanal yöneticisi aktif; iCal kaydı yazılmadı.";
        var result = await RoomAllocationLock.RunAsync(db, new[] { roomId }, async () =>
        {
            // The HTTP request runs outside the transaction. Re-read scalar values rather than
            // the tracked room snapshot so an in-flight old feed cannot write after a rename.
            var current = await db.Rooms.AsNoTracking().Where(r => r.Id == roomId && r.IsActive)
                .Select(r => r.RoomCode).SingleOrDefaultAsync(ct);
            if (current != roomCode) return "Oda kodu veya durumu değişmiş; güncel ayarlarla tekrar senkronize edin.";
            var settings = await _serviceProvider.GetRequiredService<ISiteSettingService>().GetAllAsync();
            if (settings.GetValueOrDefault(ChannelSourceGuard.IcalSettingKey) != "true")
                return "iCal senkronizasyonu kapatıldı; kayıt yazılmadı.";
            if (settings.GetValueOrDefault($"ical_{channel}_{roomCode}") != url
                || !IsPlatformEnabled(settings, channel, roomCode))
                return "iCal adresi veya durumu değişmiş; güncel ayarlarla tekrar senkronize edin.";
            return await work();
        }, ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return result;
    }

    private static async Task<int> ReconcileBlocksAsync(ApplicationDbContext db, int roomId, string source,
        List<FeedRange> incoming, List<ChangedRange> changes, CancellationToken ct,
        List<FeedRange>? created = null, List<int>? ignoredReservationIds = null)
    {
        var existing = await db.BlockedDates.Where(b => b.TenantId == db.CurrentTenantId
            && b.RoomId == roomId && b.Source == source && b.ExternalId != null).ToListAsync(ct);
        var issueSource = source + " block";
        var incomingIds = incoming.Select(r => r.Uid).ToList();
        var pending = new List<FeedRange>();
        var count = 0;
        foreach (var range in incoming)
        {
            var current = existing.FirstOrDefault(b => b.ExternalId == range.Uid);
            var collision = await db.Reservations.AnyAsync(r => r.TenantId == db.CurrentTenantId
                && r.RoomId == roomId && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                && (ignoredReservationIds == null || !ignoredReservationIds.Contains(r.Id))
                && r.CheckInDate < range.End && r.CheckOutDate > range.Start, ct)
                || await db.BlockedDates.AnyAsync(b => b.TenantId == db.CurrentTenantId
                    && b.RoomId == roomId && b.Id != (current == null ? 0 : current.Id)
                    && b.StartDate < range.End && b.EndDate > range.Start
                    && !(b.Source == source && b.ExternalId != null && !incomingIds.Contains(b.ExternalId)), ct);
            collision |= db.Reservations.Local.Any(r => r.TenantId == db.CurrentTenantId
                && r.RoomId == roomId && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                && r.CheckInDate < range.End && r.CheckOutDate > range.Start);
            collision |= existing.Any(b => b != current && incomingIds.Contains(b.ExternalId!)
                    && b.StartDate < range.End && b.EndDate > range.Start)
                || pending.Any(b => b.Start < range.End && b.End > range.Start);
            if (collision)
            {
                count++;
                await SetIssueAsync(db, roomId, issueSource, range, "Blok tarihleri dolu; kayıt yeniden incelenmeli.", ct);
                continue;
            }
            await ResolveIssueAsync(db, roomId, issueSource, range.Uid, ct);
            if (current == null)
            {
                db.BlockedDates.Add(new BlockedDate { TenantId = db.CurrentTenantId, RoomId = roomId,
                    StartDate = range.Start, EndDate = range.End, Source = source, ExternalId = range.Uid,
                    Notes = $"{source} üzerinden otomatik senkronize edildi.", CreatedAt = DateTime.Now });
                changes.Add(new(range.Start, range.End));
                created?.Add(range);
                pending.Add(range);
            }
            else if (current.StartDate != range.Start || current.EndDate != range.End)
            {
                changes.Add(new(current.StartDate, current.EndDate));
                current.StartDate = range.Start;
                current.EndDate = range.End;
                changes.Add(new(range.Start, range.End));
            }
        }
        var ids = incomingIds.ToHashSet();
        foreach (var gone in existing.Where(b => b.EndDate > DateTime.Today && !ids.Contains(b.ExternalId!)))
        {
            changes.Add(new(gone.StartDate, gone.EndDate));
            db.BlockedDates.Remove(gone);
            await ResolveIssueAsync(db, roomId, issueSource, gone.ExternalId!, ct);
        }
        foreach (var staleIssue in await db.ICalSyncIssues.Where(i => i.TenantId == db.CurrentTenantId
            && i.RoomId == roomId && i.Source == issueSource && !i.IsResolved
            && !incomingIds.Contains(i.ExternalId)).ToListAsync(ct))
            staleIssue.IsResolved = true;
        return count;
    }

    private static async Task SetIssueAsync(ApplicationDbContext db, int roomId, string source,
        FeedRange range, string message, CancellationToken ct)
    {
        var issue = await db.ICalSyncIssues.FirstOrDefaultAsync(i => i.TenantId == db.CurrentTenantId
            && i.RoomId == roomId && i.Source == source && i.ExternalId == range.Uid, ct);
        if (issue == null)
        {
            issue = new ICalSyncIssue { TenantId = db.CurrentTenantId, RoomId = roomId,
                Source = source, ExternalId = range.Uid, CreatedAt = DateTime.UtcNow };
            db.ICalSyncIssues.Add(issue);
        }
        issue.StartDate = range.Start;
        issue.EndDate = range.End;
        issue.Message = message;
        issue.IsResolved = false;
    }

    private static async Task ResolveIssueAsync(ApplicationDbContext db, int roomId, string source,
        string uid, CancellationToken ct)
    {
        var issue = await db.ICalSyncIssues.FirstOrDefaultAsync(i => i.TenantId == db.CurrentTenantId
            && i.RoomId == roomId && i.Source == source && i.ExternalId == uid && !i.IsResolved, ct);
        if (issue != null) issue.IsResolved = true;
    }

    private async Task AfterCommitAsync(int roomId, List<ChangedRange> changes,
        List<ReservationNotice> notices, IReservationNotificationService notifications, CancellationToken ct)
    {
        var cache = _serviceProvider.GetRequiredService<TenantAvailabilityCache>();
        foreach (var range in changes) cache.Invalidate(roomId, range.Start, range.End);
        foreach (var notice in notices)
        {
            try { await notifications.NotifyICalReservationAsync(notice.Reservation.Id, "Airbnb", notice.Cancelled); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "iCal rezervasyon bildirimi gönderilemedi: #{Id}", notice.Reservation.Id);
            }
        }
    }
}
