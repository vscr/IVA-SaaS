using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using System.Globalization;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed partial class ChannexBookingService(ApplicationDbContext db, ChannexStagingClient client, IDataProtectionProvider protection,
    TenantMemoryCache cache, IChannexRuntimeGuard? runtimeGuard = null)
{
    private const string CrsOfflineChannel = "crs-offline";
    private readonly IDataProtector protector = protection.CreateProtector("IVA.Channex.NormalizedBooking.v1");

    public async Task<bool> PollAsync(ChannelConnection connection, ChannexOptions options, CancellationToken ct)
    {
        var seen = new HashSet<string>();
        var allParsed = true;
        // Read a stable set before ACK mutates pagination; process all captured pages, then drain again.
        for (var round = 0; round < 10; round++)
        {
            var found = new List<JsonElement>();
            for (var page = 1; page <= 100; page++)
            {
                var result = await client.SendAsync(options.Environment, HttpMethod.Get,
                    $"booking_revisions/feed?filter[property_id]={Guid.Parse(options.PropertyId):D}&order[inserted_at]=asc&pagination[limit]=100&pagination[page]={page}", options.ApiKey, null, ct);
                var data = result.GetProperty("data");
                foreach (var item in data.EnumerateArray())
                    if (seen.Add(item.GetProperty("id").GetString()!)) found.Add(item.Clone());
                var meta = result.GetProperty("meta");
                if (page * meta.GetProperty("limit").GetInt32() >= meta.GetProperty("total").GetInt32() || data.GetArrayLength() == 0) break;
                if (page == 100) throw new ChannexStagingException("Rezervasyon akışı sayfa sınırına ulaştı; bekleyen kayıtları kontrol edin.");
            }
            if (found.Count == 0) return allParsed;
            foreach (var item in found)
            {
                ct.ThrowIfCancellationRequested();
                try { await ReceiveCoreAsync(connection.Id, ChannexBookingData.Parse(item), options, ct,
                    acknowledge: true, fromUnacknowledgedFeed: true); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    allParsed = false;
                    db.ChangeTracker.Clear();
                    await IssueAsync(connection.Id, "invalid_revision", item.GetProperty("id").ToString(),
                        "Revizyon okunamadı. Diğer kayıtların işlenmesine devam edildi; bu revizyon için manuel kontrol gerekiyor.", ct);
                }
            }
        }
        throw new ChannexStagingException("Rezervasyon akışı boşaltılamadı. Yeniden çalıştırın ve bekleyen kayıtları kontrol edin.");
    }

    public Task ReceiveAsync(int connectionId, ChannexBookingData data, ChannexOptions options, CancellationToken ct, bool acknowledge = true) =>
        ReceiveCoreAsync(connectionId, data, options, ct, acknowledge, fromUnacknowledgedFeed: false);

    private async Task ReceiveCoreAsync(int connectionId, ChannexBookingData data, ChannexOptions options,
        CancellationToken ct, bool acknowledge, bool fromUnacknowledgedFeed)
    {
        // This single-property PMS must not ACK another hotel's messages on a shared API key.
        if (!string.Equals(data.PropertyId, options.PropertyId, StringComparison.OrdinalIgnoreCase))
        {
            await IssueAsync(connectionId, "foreign_property", data.RevisionId, "Seçilen otele ait olmayan revizyon atlandı ve ACK gönderilmedi.", ct);
            return;
        }
        if (!Guid.TryParse(data.RevisionId, out _))
            throw new ChannexStagingException("Revizyon kimliği geçersiz.");
        int revisionId;
        await using (var stagingTransaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct) : null)
        {
            var revision = await db.ChannelBookingRevisions.SingleOrDefaultAsync(r =>
                r.ChannelConnectionId == connectionId && r.ExternalRevisionId == data.RevisionId, ct);
            if (revision == null)
            {
                revision = new ChannelBookingRevision
                {
                    ChannelConnectionId = connectionId, ExternalRevisionId = data.RevisionId,
                    ExternalBookingId = Cut(data.BookingId, 100), UniqueBookingId = $"channex:{data.BookingId}",
                    ChannelCode = "channex", OtaChannel = NormalizeInboundChannel(data, options),
                    OtaReservationCode = Cut(data.OtaCode, 100), ReceivedAt = DateTime.UtcNow,
                    Status = data.Status switch { "cancelled" => ChannelBookingRevisionStatus.Cancelled,
                        "modified" => ChannelBookingRevisionStatus.Modified, _ => ChannelBookingRevisionStatus.New },
                    ProtectedPayload = protector.Protect(JsonSerializer.Serialize(data))
                };
                db.ChannelBookingRevisions.Add(revision);
            }
            if (revision.ProtectedPayload == null)
                throw new ChannexStagingException("Kalıcı revizyon payload'ı yok; ACK gönderilmedi.");
            if (revision.ProcessedAt != null && revision.AcknowledgedAt != null && !fromUnacknowledgedFeed) return;
            // An existing revision always wins over a repeated envelope, including after remote ACK.
            data = ReadPayload(revision);
            if (!string.Equals(data.PropertyId, options.PropertyId, StringComparison.OrdinalIgnoreCase))
                throw new ChannexStagingException("Saklanan revizyon farklı property'ye ait; ACK gönderilmedi.");
            // A resend can reset the provider's ACK while our durable processing marker is still valid.
            // Only a fresh unacknowledged-feed delivery invalidates the old ACK; recovery/local replay
            // remains a no-op. Persist this before HTTP so a failed re-ACK uses the existing retry path.
            if (fromUnacknowledgedFeed) revision.AcknowledgedAt = null;
            revision.OtaChannel ??= NormalizeInboundChannel(data, options);
            await db.SaveChangesAsync(ct);
            if (stagingTransaction != null) await stagingTransaction.CommitAsync(ct);
            revisionId = revision.Id;
        }
        await ProcessStoredAsync(revisionId, options, ct, acknowledge);
    }

    private async Task ProcessStoredAsync(int revisionId, ChannexOptions options, CancellationToken ct, bool acknowledge)
    {
        var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.Id == revisionId, ct);
        if (revision.ProcessedAt != null && revision.AcknowledgedAt != null) return;
        if (revision.ProtectedPayload == null)
            throw new ChannexStagingException("Kalıcı revizyon payload'ı yok; ACK gönderilmedi.");
        var data = ReadPayload(revision);
        if (!string.Equals(data.PropertyId, options.PropertyId, StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Saklanan revizyon farklı property'ye ait; ACK gönderilmedi.");
        if (revision.AcknowledgedAt == null && revision.LastError != null)
        {
            if (acknowledge) await AcknowledgeStoredAsync(revision.Id, data.RevisionId, options, ct);
            return; // ACK failure retry performs only ACK; replay starts on a later local pass.
        }
        if (revision.ProcessedAt == null)
        {
            var prior = await db.ChannelBookingRevisions.AnyAsync(r => r.ChannelConnectionId == revision.ChannelConnectionId
                && r.UniqueBookingId == revision.UniqueBookingId && r.Id < revision.Id && r.ProcessedAt == null, ct);
            if (prior)
            {
                revision.AttemptCount++;
                revision.LastError = "Aynı booking'in önceki revizyonu yerel işleme bekliyor.";
                await db.SaveChangesAsync(ct);
                if (acknowledge && revision.AcknowledgedAt == null)
                    await AcknowledgeStoredAsync(revision.Id, data.RevisionId, options, ct);
                return;
            }
            try { await ApplyAsync(revision, data, options, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await PersistProcessingFailureAsync(revision.Id, data, ex, ct);
                if (acknowledge && revision.AcknowledgedAt == null)
                    await AcknowledgeStoredAsync(revision.Id, data.RevisionId, options, ct);
                return;
            }
        }
        if (acknowledge && revision.AcknowledgedAt == null)
            await AcknowledgeStoredAsync(revision.Id, data.RevisionId, options, ct);
    }

    private async Task PersistProcessingFailureAsync(int revisionId, ChannexBookingData data,
        Exception error, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.Id == revisionId, ct);
        revision.AttemptCount++;
        revision.LastError = error is ChannexStagingException ? Cut(error.Message, 1900)
            : "Revizyon işlenemedi. Yerel gelen kutusundan yeniden deneyin.";
        await IssueAsync(revision.ChannelConnectionId, "booking_error", data.RevisionId, revision.LastError, ct);
        if (transaction != null) await transaction.CommitAsync(ct);
    }

    private async Task AcknowledgeStoredAsync(int revisionId, string externalRevisionId, ChannexOptions options,
        CancellationToken ct)
    {
        try
        {
            await client.SendAsync(options.Environment, HttpMethod.Post,
                $"booking_revisions/{Guid.Parse(externalRevisionId):D}/ack", options.ApiKey, new { }, ct);
            var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.Id == revisionId, ct);
            revision.AcknowledgedAt = DateTime.UtcNow;
            if (revision.ProcessedAt != null) revision.LastError = null;
            else if (revision.LastError?.StartsWith("Channex ACK gönderilemedi", StringComparison.Ordinal) == true)
                revision.LastError = null;
            foreach (var issue in await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == revision.ChannelConnectionId
                && i.ExternalReference == externalRevisionId && i.IssueType == "ack_error" && !i.IsResolved).ToListAsync(ct))
            { issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow; }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            var revision = await db.ChannelBookingRevisions.SingleAsync(r => r.Id == revisionId, ct);
            revision.AttemptCount++;
            revision.LastError = ex is ChannexStagingException { HttpStatus: 401 or 403 }
                ? "Channex ACK gönderilemedi. " + ChannexCycleHealth.ApiKeyError
                : "Channex ACK gönderilemedi; güvenli yerel revizyondan yeniden denenecek.";
            await db.SaveChangesAsync(ct);
            await IssueAsync(revision.ChannelConnectionId, "ack_error", externalRevisionId, revision.LastError, ct);
        }
    }

    public async Task ApplyAsync(ChannelBookingRevision revision, ChannexBookingData data, ChannexOptions options, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await ChannelSourceGuard.ChannexMayWriteAsync(db, ct))
            throw new ChannexStagingException("Channex kanal kaynağı değil; revizyon yazılmadı ve gelen kutusunda bekliyor.");
        if (runtimeGuard != null) await runtimeGuard.EnsureActiveAsync(options, ct);
        else if (!ChannexActivation.IsRuntimeActive(true, true, options))
            throw new ChannexStagingException("Channex bağlantısı geçerli değil; revision uygulanmadı.");
        revision.RequiresReview = false;
        if (!Guid.TryParse(data.BookingId, out _)) throw new ChannexStagingException("Rezervasyon kimliği eksik veya geçersiz.");
        var prefix = $"channex:{data.PropertyId}:{data.BookingId}:";
        var existing = await db.Reservations.Where(r => r.ExternalId != null && r.ExternalId.StartsWith(prefix)).ToListAsync(ct);
        using var changeActor = data.Status == "modified" ? ChangeActor.Begin("Channex") : null;
        (int RoomId, DateTime Start, DateTime End)? previousStay = null;
        if (data.Status == "modified")
        {
            previousStay = await ApplyModificationAsync(revision, data, existing, options, ct);
        }
        else if (data.Status == "cancelled")
        {
            foreach (var reservation in existing)
            {
                if (reservation.Status is ReservationStatus.CheckedIn or ReservationStatus.CheckedOut or ReservationStatus.NoShow)
                {
                    revision.RequiresReview = true;
                    await IssueAsync(revision.ChannelConnectionId, "cancellation_review", data.BookingId, "Giriş/çıkış işlemi yapılmış rezervasyon için iptal geldi. Yönetici kontrolü gerekiyor.", ct);
                }
                else reservation.Status = ReservationStatus.Cancelled;
                Invalidate(reservation);
            }
        }
        else if (data.Status == "new")
        {
            var cancelledBefore = await db.ChannelBookingRevisions.AnyAsync(r => r.ChannelConnectionId == revision.ChannelConnectionId && r.ExternalBookingId == data.BookingId && r.Status == ChannelBookingRevisionStatus.Cancelled && r.ProcessedAt != null, ct);
            if (existing.Count == 0 && !cancelledBefore)
            {
                if (data.Rooms.Count == 0 || data.Currency.Length != 3 || data.Rooms.Count > 100)
                    throw new ChannexStagingException("Rezervasyonun oda veya para birimi bilgisi eksik/geçersiz.");
                // Aggregation: the OTA booking targets a room TYPE; assign a free physical room within it.
                var types = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
                    .Where(t => t.IsActive && t.ChannelPropertyMapping.ChannelConnectionId == revision.ChannelConnectionId && t.ChannelPropertyMapping.ExternalPropertyId == data.PropertyId)
                    .ToListAsync(ct);
                // Validate ALL segments before adding any reservation, in addition to the enclosing SQL transaction.
                var prepared = data.Rooms.Select(segment =>
                {
                    var type = types.SingleOrDefault(t => t.ExternalRoomTypeId == segment.RoomTypeId)
                        ?? throw new ChannexStagingException("OTA oda tipi eşleştirilmemiş. Gelen kayıt saklandı; eşleştirmeyi tamamlayıp yeniden deneyin.");
                    var members = type.Members.Where(m => m.IsActive && m.Room.IsActive).Select(m => m.Room).OrderBy(r => r.RoomCode).ToList();
                    if (members.Count == 0)
                        throw new ChannexStagingException("OTA oda tipinde atanabilecek aktif oda yok. Gelen kayıt saklandı; eşleştirmeyi kontrol edin.");
                    var start = Date(segment.Arrival, data.Arrival);
                    var end = Date(segment.Departure, data.Departure);
                    var amount = segment.Amount ?? (data.Rooms.Count == 1 ? data.Amount : null);
                    if (end <= start || amount == null || amount < 0 || amount > 9999999999999999.99m || decimal.Round(amount.Value, 2) != amount.Value || segment.Adults < 1 || segment.Children < 0)
                        throw new ChannexStagingException("Rezervasyon tarihi, tutarı veya kişi sayısı geçersiz.");
                    return (segment, type, members, start, end, amount: amount.Value);
                }).ToList();
                // Same tenant+room locks (ascending) as website/admin/agency writes, so no direct booking can take a
                // room between this availability check and the insert. A real OTA conflict is still stored below
                // as overbooking with an operator issue; it is never dropped.
                await RoomAllocationLock.AcquireAsync(db, prepared.SelectMany(p => p.members).Select(r => r.Id), ct);
                var assignedRoomIds = new HashSet<int>();
                for (var index = 0; index < prepared.Count; index++)
                {
                    var (segment, type, members, start, end, amount) = prepared[index];
                    // Pick a physical room of this type that is free for the stay and not already used by this booking.
                    Room? free = null;
                    foreach (var room in members)
                    {
                        if (assignedRoomIds.Contains(room.Id)) continue;
                        var busy = await db.Reservations.AnyAsync(r => r.RoomId == room.Id && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow && r.CheckInDate < end && r.CheckOutDate > start, ct)
                            || db.Reservations.Local.Any(r => r.RoomId == room.Id && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow && r.CheckInDate < end && r.CheckOutDate > start)
                            || await db.BlockedDates.AnyAsync(b => b.RoomId == room.Id && b.StartDate < end && b.EndDate > start, ct);
                        if (!busy) { free = room; break; }
                    }
                    // Never drop an OTA booking: if no room is free, assign a deterministic one and flag for review.
                    var chosen = free ?? members.FirstOrDefault(r => !assignedRoomIds.Contains(r.Id)) ?? members[0];
                    // IVA's adult and child limits are separate. OTA totals are already priced by the
                    // provider, and this payload has counts but no child ages, so preserve its amount.
                    var conflict = free == null || segment.Adults > chosen.Capacity
                        || segment.Children > chosen.MaxChildren;
                    assignedRoomIds.Add(chosen.Id);
                    var reservation = new Reservation
                    {
                        RoomId = chosen.Id, CheckInDate = start, CheckOutDate = end,
                        GuestName = Cut(string.IsNullOrWhiteSpace(data.GuestName) ? "OTA Misafiri" : data.GuestName, 150),
                        GuestEmail = Cut(data.Email, 150), GuestPhone = Cut(data.Phone, 20), GuestCount = segment.Adults, ChildCount = segment.Children,
                        Source = Source(data.Ota), PaymentMethod = PaymentMethods.Other, Status = ReservationStatus.Confirmed,
                        Currency = data.Currency.ToUpperInvariant(), TotalPrice = amount, PaidAmount = 0,
                        ExternalId = prefix + index, Notes = Cut($"Channex | {data.Ota} | OTA No: {data.OtaCode}" + (conflict ? " | ÇAKIŞMA / KAPASİTE İNCELEMESİ GEREKİYOR" : ""), 1000)
                    };
                    // Fiyat planı: Standart ya da OTA'da satılan IVA planı (misafir sitesindeki gibi dondurulur).
                    var inbound = await ResolveInboundRatePlanAsync(type, segment, requireId: false, ct);
                    FreezeRatePlan(reservation, inbound.Plan, chosen.PriceIncludesBreakfast);
                    if (!inbound.Known) await UnmappedRatePlanIssueAsync(revision.ChannelConnectionId, data, inbound.ExternalId, ct);
                    db.Reservations.Add(reservation);
                    existing.Add(reservation);
                    if (conflict)
                    {
                        revision.RequiresReview = true;
                        await IssueAsync(revision.ChannelConnectionId, "overbooking", data.BookingId, "OTA rezervasyonu çakışma/kapasite uyarısıyla kaydedildi. Misafir için oda düzenlemesi gerekiyor.", ct);
                    }
                    Invalidate(reservation);
                }
            }
        }
        else throw new ChannexStagingException("Desteklenmeyen revizyon durumu; kayıt inceleme için saklandı.");
        revision.ProcessedAt = DateTime.UtcNow;
        revision.LastError = null;
        revision.Reservation = existing.FirstOrDefault();
        foreach (var issue in await db.ChannelSyncIssues.Where(i => i.ChannelConnectionId == revision.ChannelConnectionId
            && !i.IsResolved && i.ExternalReference == data.RevisionId && i.IssueType == "booking_error").ToListAsync(ct))
        { issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow; }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct); // ACK is strictly after this commit.
        if (previousStay is { } stay)
        {
            Invalidate(stay.RoomId, stay.Start, stay.End);
            Invalidate(existing[0]);
        }
    }

    public async Task RetryAsync(int revisionId, ChannexOptions options, CancellationToken ct)
    {
        var revision = await db.ChannelBookingRevisions.Include(r => r.ChannelConnection).SingleAsync(r => r.Id == revisionId, ct);
        if (revision.ChannelConnection.ProviderCode != ChannexStagingMappingService.ProviderCode || revision.ProtectedPayload == null)
            throw new ChannexStagingException("Channex gelen kutusu kaydı bulunamadı.");
        await ProcessStoredAsync(revision.Id, options, ct, acknowledge: true);
    }

    public async Task IssueAsync(int connectionId, string kind, string reference, string message, CancellationToken ct)
    {
        if (!await db.ChannelSyncIssues.AnyAsync(i => i.ChannelConnectionId == connectionId && i.IssueType == kind && i.ExternalReference == reference && !i.IsResolved, ct))
            db.ChannelSyncIssues.Add(new ChannelSyncIssue { ChannelConnectionId = connectionId, IssueType = kind, ExternalReference = Cut(reference, 200), Message = Cut(message, 2000), Severity = ChannelSyncIssueSeverity.Error });
        await db.SaveChangesAsync(ct);
    }

    public ChannexBookingData ReadPayload(ChannelBookingRevision revision) =>
        JsonSerializer.Deserialize<ChannexBookingData>(protector.Unprotect(revision.ProtectedPayload!))!;
    private static DateTime Date(string value, string fallback) => DateTime.ParseExact(string.IsNullOrEmpty(value) ? fallback : value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Cut(string value, int max) => value.Length <= max ? value : value[..max];
    private static string Source(string ota) => ota.ToLowerInvariant() switch
    { "booking.com" or "bookingcom" or "booking" => ReservationSources.Booking, "airbnb" => ReservationSources.Airbnb, "expedia" or "hotels.com" => ReservationSources.Hotels, _ => ReservationSources.Other };
    private static string? NormalizeInboundChannel(ChannexBookingData data, ChannexOptions options) =>
        options.Environment == ChannexEnvironment.Staging && data.Ota == "Offline" ? CrsOfflineChannel
            : data.Ota?.Trim().ToLowerInvariant() switch
            {
                "booking" or "booking.com" or "bookingcom" => "booking",
                "airbnb" => "airbnb",
                "hotels" or "hotels.com" or "expedia" => "hotels",
                _ => null
            };
    private void Invalidate(Reservation reservation) =>
        Invalidate(reservation.RoomId, reservation.CheckInDate, reservation.CheckOutDate);

    private void Invalidate(int roomId, DateTime start, DateTime end)
    {
        for (var date = new DateTime(start.Year, start.Month, 1); date <= end; date = date.AddMonths(1))
        {
            cache.Remove($"availability_overview_{date.Year}_{date.Month}");
            cache.Remove($"public_availability_grid_{date.Year}_{date.Month}");
            cache.Remove($"public_room_calendar_{roomId}_{date.Year}_{date.Month}");
            if (date.Year == end.Year && date.Month == end.Month) break;
        }
    }
}
