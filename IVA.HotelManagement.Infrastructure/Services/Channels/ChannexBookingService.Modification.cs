using System.Globalization;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed partial class ChannexBookingService
{
    private async Task<(int RoomId, DateTime Start, DateTime End)?> ApplyModificationAsync(
        ChannelBookingRevision revision, ChannexBookingData data, List<Reservation> existing,
        ChannexOptions options, CancellationToken ct)
    {
        async Task<(int, DateTime, DateTime)?> ReviewAsync(string reason)
        {
            revision.RequiresReview = true;
            await IssueAsync(revision.ChannelConnectionId, "booking_modification", data.BookingId,
                "OTA değişikliği yönetici incelemesi bekliyor. " + reason, ct);
            return null;
        }

        if (existing.Count != 1 || data.Rooms.Count != 1)
            return await ReviewAsync("Mevcut ve gelen rezervasyonun tek oda olduğu doğrulanamadı.");

        var reservation = existing[0];
        var segment = data.Rooms[0];
        var arrival = string.IsNullOrEmpty(segment.Arrival) ? data.Arrival : segment.Arrival;
        var departure = string.IsNullOrEmpty(segment.Departure) ? data.Departure : segment.Departure;
        var amount = segment.Amount ?? data.Amount;
        if (!DateTime.TryParseExact(arrival, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !DateTime.TryParseExact(departure, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || end <= start
            || amount is null or < 0 or > 9999999999999999.99m || decimal.Round(amount.Value, 2) != amount.Value
            || segment.Adults < 1 || segment.Children < 0 || data.Currency.Length != 3)
            return await ReviewAsync("Gelen tarih, tutar, para birimi veya kişi sayısı geçersiz.");

        var mappings = await db.ChannelRoomTypes.AsNoTracking().Include(t => t.Members)
            .Where(t => t.IsActive && t.ExternalRoomTypeId == segment.RoomTypeId
                && t.ChannelPropertyMapping.ChannelConnectionId == revision.ChannelConnectionId
                && t.ChannelPropertyMapping.ExternalPropertyId == data.PropertyId)
            .ToListAsync(ct);
        // Gelen plan oda tipinin Standart planı ya da OTA'da satılan bir IVA planının eşlemesi olmalı; tanınmayan plan incelemeye gider.
        var inbound = mappings.Count != 1 || string.IsNullOrWhiteSpace(mappings[0].ExternalRatePlanId) ? null
            : await ResolveInboundRatePlanAsync(mappings[0], segment, requireId: true, ct);
        if (inbound is not { Known: true })
            return await ReviewAsync("Gelen oda tipi ve fiyat planı tek bir aktif eşlemeyle doğrulanamadı.");
        var candidateIds = mappings[0].Members.Where(m => m.IsActive).Select(m => m.RoomId).ToArray();
        if (candidateIds.Length == 0)
            return await ReviewAsync("Eşleşen oda tipinde aktif oda yok.");

        // The feed is ordered per pull, but a historical recovery can deliver an old revision later.
        // Verify the provider's current revision before taking room locks, including for pre-existing PMS bookings.
        if (!await IsLatestModificationAsync(data, options, ct))
            return null;

        var oldRoomId = reservation.RoomId;
        await RoomAllocationLock.AcquireAsync(db, candidateIds.Append(oldRoomId), ct);
        var entry = db.Entry(reservation);
        await entry.ReloadAsync(ct);
        if (entry.State == EntityState.Detached)
        {
            existing.Clear();
            return await ReviewAsync("Bağlı PMS rezervasyonu artık bulunamıyor.");
        }
        if (reservation.RoomId != oldRoomId)
            throw new ChannexStagingException("Rezervasyonun odası işlem sırasında değişti. Revizyon yeniden denenecek.");

        if (reservation.Status is not (ReservationStatus.Pending or ReservationStatus.Confirmed)
            || reservation.InvoiceIssued)
            return await ReviewAsync("Rezervasyon durumu veya kesilmiş fatura otomatik değişikliğe izin vermiyor.");
        if (!string.Equals(reservation.Currency, data.Currency, StringComparison.OrdinalIgnoreCase))
            return await ReviewAsync("Gelen para birimi mevcut rezervasyondan farklı.");
        if (reservation.PrepaymentAmount > 0)
            return await ReviewAsync("Rezervasyonda ön ödeme tutarı tanımlı. Yeni toplam ve ön ödeme birlikte incelenmeli.");
        if (reservation.PaidAmount != 0
            || await db.PaymentEntries.AnyAsync(p => p.ReservationId == reservation.Id, ct)
            || await db.Payments.AnyAsync(p => p.ReservationId == reservation.Id && p.Status != "Failed", ct))
            return await ReviewAsync("Rezervasyonda tahsilat geçmişi veya ödeme işlemi var.");
        if (await db.ReservationExtraServices.AnyAsync(s => s.ReservationId == reservation.Id, ct)
            || segment.Children != reservation.ChildCount && !string.IsNullOrWhiteSpace(reservation.ChildAges)
            || (segment.Adults != reservation.GuestCount || segment.Children != reservation.ChildCount)
                && await db.ReservationGuests.AnyAsync(g => g.ReservationId == reservation.Id, ct))
            return await ReviewAsync("Ek hizmet veya mevcut konaklayan bilgileri kontrol edilmeli.");

        var candidates = await db.Rooms.AsNoTracking()
            .Where(r => candidateIds.Contains(r.Id) && r.IsActive && r.Capacity >= segment.Adults && r.MaxChildren >= segment.Children)
            .OrderByDescending(r => r.Id == oldRoomId).ThenBy(r => r.RoomCode).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.PriceIncludesBreakfast }).ToListAsync(ct);
        foreach (var candidate in candidates)
        {
            var roomId = candidate.Id;
            if (await db.Reservations.AnyAsync(r => r.Id != reservation.Id && r.RoomId == roomId
                    && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                    && r.CheckInDate < end && r.CheckOutDate > start, ct)
                || await db.BlockedDates.AnyAsync(b => b.RoomId == roomId && b.StartDate < end && b.EndDate > start, ct))
                continue;

            var previousStay = (oldRoomId, reservation.CheckInDate, reservation.CheckOutDate);
            reservation.RoomId = roomId;
            reservation.CheckInDate = start;
            reservation.CheckOutDate = end;
            reservation.GuestCount = segment.Adults;
            reservation.ChildCount = segment.Children;
            reservation.TotalPrice = amount.Value;
            // Plan değiştiyse dondurulan plan alanları yeni plana göre yenilenir; aynı plan kaldıysa personel düzeltmeleri korunur.
            if (reservation.RatePlanName != inbound.Plan?.Name || reservation.NonRefundable != (inbound.Plan?.NonRefundable == true)
                || inbound.Plan != null && reservation.BoardType == null)
                FreezeRatePlan(reservation, inbound.Plan, candidate.PriceIncludesBreakfast);
            return previousStay;
        }
        return await ReviewAsync("Yeni tarihler ve kişi sayısı için müsait oda bulunamadı.");
    }

    private async Task<bool> IsLatestModificationAsync(ChannexBookingData data, ChannexOptions options, CancellationToken ct)
    {
        var bookingId = Guid.Parse(data.BookingId);
        var result = await client.SendAsync(options.Environment, HttpMethod.Get, $"bookings/{bookingId:D}", options.ApiKey, null, ct);
        var booking = result.GetProperty("data");
        var attributes = booking.GetProperty("attributes");
        if (!Guid.TryParse(booking.GetProperty("id").GetString(), out var returnedId) || returnedId != bookingId
            || attributes.TryGetProperty("property_id", out var property)
                && (!Guid.TryParse(property.GetString(), out var propertyId) || propertyId != Guid.Parse(options.PropertyId))
            || !Guid.TryParse(attributes.GetProperty("revision_id").GetString(), out var latest))
            throw new ChannexStagingException("Channex'teki son rezervasyon revizyonu doğrulanamadı. Revizyon yeniden denenecek.");
        return latest == Guid.Parse(data.RevisionId);
    }
}
