using System.Globalization;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed record ChannexOccupancyRate(int Occupancy, decimal Rate);

/// <summary>One ARI cell. <see cref="Rate"/> is the per_room price, or the primary-occupancy price of a per_person
/// plan; <see cref="Rates"/> is set only for per_person plans and then carries every occupancy 1..Capacity.
/// <see cref="MaxStay"/> 0 = no maximum (Channex <c>max_stay</c> default). Snapshots written before StopSell/MaxStay existed
/// deserialize to the defaults, so an upgrade sends nothing for them.
/// <see cref="LocalRatePlanId"/> boş = Standart plan (oda tipinin stoğunu taşır); dolu = OTA'da satılan IVA fiyat planı
/// (yalnız fiyat/kısıt, stok oda tipi başına bir kez gönderilir). <see cref="PlanClosed"/> = plan OTA'da satışa kapalı
/// (işaret kaldırıldı, pasif ya da silindi): fiyat gönderilmez, <c>stop_sell=true</c>. Eski anlık görüntüler varsayılanlarla
/// (Standart, açık) okunur. <see cref="StockOnly"/> = boşaltılmış (aktif odası kalmamış) eşlenmiş tip: yalnız stok 0
/// gönderilir ve geri okunur; fiyat ve konaklama kısıtı ne gönderilir ne karşılaştırılır.</summary>
public sealed record ChannexDay(string PropertyId, string RoomTypeId, string RatePlanId, DateOnly Date, int Availability, decimal? Rate,
    IReadOnlyList<ChannexOccupancyRate>? Rates = null, int MinStayArrival = 1,
    bool ClosedToArrival = false, bool ClosedToDeparture = false, bool StopSell = false, int MaxStay = 0,
    int? LocalRatePlanId = null, bool PlanClosed = false, bool StockOnly = false);
public sealed record ChannexAriBatch(string Endpoint, IReadOnlyList<Dictionary<string, object>> Values,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? TaskIds = null);

public static class ChannexAri
{
    // IVA's price source is TRY major units. Reject other currencies rather than applying an implicit FX conversion.
    public static long ToMinor(decimal rate)
    {
        if (!IsValidRate(rate))
            throw new ChannexStagingException("Gönderilecek TRY fiyatı pozitif ve en fazla iki ondalık basamaklı olmalıdır.");
        return checked((long)(rate * 100m));
    }

    public static bool IsValidRate(decimal rate) => rate > 0 && rate <= long.MaxValue / 100m && decimal.Round(rate, 2) == rate;

    public static bool HasValidRates(ChannexDay day) =>
        day.Rate is { } rate && IsValidRate(rate) && (day.Rates == null || day.Rates.All(r => IsValidRate(r.Rate)));

    // IVA prices a night by adults: nightly price + max(0, adults - BaseGuestCount) × ExtraGuestPrice. Children use
    // the separate MaxChildren limit and tenant age policy. Channex occupancy options cover 1..Capacity adults; the primary option is the
    // room type's default occupancy, whose price is always the nightly price.
    public static int PrimaryOccupancy(Room room) => Math.Min(room.BaseGuestCount, room.Capacity);

    public static IReadOnlyList<ChannexOccupancyRate> OccupancyRates(Room room, decimal nightly) =>
        Enumerable.Range(1, room.Capacity)
            .Select(adults => new ChannexOccupancyRate(adults, nightly + Math.Max(0, adults - room.BaseGuestCount) * room.ExtraGuestPrice))
            .ToList();

    public static bool VariesByOccupancy(Room room) => room.ExtraGuestPrice != 0 && room.Capacity > room.BaseGuestCount;

    /// <summary>
    /// OTA'da satılan IVA fiyat planının günü: Standart günün her kişi fiyatına plan yüzdesi misafir sitesiyle aynı
    /// fonksiyonla (<see cref="RatePlanPricing.Apply"/>, tam liraya, sıfırdan uzağa yuvarlama) uygulanır. Kısıtlar
    /// (en az/en çok gece, giriş/çıkış kapalı, satış durdurma) Standart'la aynıdır. Kapalı planda fiyat yoktur ve bütün gün
    /// <c>stop_sell=true</c> gider. Derived (türetilmiş) Channex planı kullanılmaz: fiyatı IVA hesaplar.
    /// </summary>
    public static ChannexDay PlanDay(ChannexDay standard, string ratePlanId, int localRatePlanId, decimal percent, bool closed)
    {
        if (closed)
            return standard with { RatePlanId = ratePlanId, LocalRatePlanId = localRatePlanId, Rate = null, Rates = null,
                StopSell = true, PlanClosed = true };
        return standard with
        {
            RatePlanId = ratePlanId, LocalRatePlanId = localRatePlanId, PlanClosed = false,
            Rate = standard.Rate is { } rate ? RatePlanPricing.Apply(rate, percent) : null,
            Rates = standard.Rates?.Select(r => new ChannexOccupancyRate(r.Occupancy, RatePlanPricing.Apply(r.Rate, percent))).ToList()
        };
    }

    // Aggregation: one Channex room type spans N physical IVA rooms. Availability = number of
    // member rooms free that night; rate = the type's shared price (members must agree — flawless
    // OTA pricing means one type = one price).
    public static ChannexDay Calculate(string propertyId, ChannelRoomType type, IReadOnlyList<Room> members, DateOnly day,
        IEnumerable<Reservation> reservations, IEnumerable<BlockedDate> blocks, bool perPerson = false)
    {
        if (string.IsNullOrEmpty(type.ExternalRoomTypeId) || string.IsNullOrEmpty(type.ExternalRatePlanId))
            throw new ChannexStagingException($"{type.Title}: oda tipi Channex ile eşleştirilmemiş. Önce içerik senkronizasyonu yapın.");
        if (members.Count == 0)
            throw new ChannexStagingException($"{type.Title}: oda tipinde aktif oda yok.");
        var date = day.ToDateTime(TimeOnly.MinValue);
        var reservationList = reservations as ICollection<Reservation> ?? reservations.ToList();
        var blockList = blocks as ICollection<BlockedDate> ?? blocks.ToList();
        decimal? price = null;
        var available = 0;
        foreach (var room in members)
        {
            var roomPrice = PriceFor(room, date);
            if (price == null) price = roomPrice;
            else if (price.Value != roomPrice)
                throw new ChannexStagingException($"{type.Title}: aynı oda tipindeki odaların fiyatı farklı ({price} ≠ {roomPrice}). Aynı fiyata getirin veya ayrı tip yapın.");
            var occupied = reservationList.Any(r => r.RoomId == room.Id && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow && r.CheckInDate.Date <= date && r.CheckOutDate.Date > date)
                || blockList.Any(b => b.RoomId == room.Id && b.StartDate.Date <= date && b.EndDate.Date > date);
            if (room.IsActive && !occupied) available++;
        }
        return new(propertyId, type.ExternalRoomTypeId, type.ExternalRatePlanId, day, available, price!.Value,
            perPerson ? OccupancyRates(members[0], price.Value) : null);
    }

    /// <summary>
    /// Heritage oda kalış kurallarının oda tipine indirgenmesi (en sıkı değer): en az gece = tipteki odaların en büyüğü,
    /// giriş/çıkış kapalı ve satış durdurma = herhangi bir odada varsa, en çok gece = kuralı olan odaların en küçüğü (hiçbirinde
    /// yoksa 0 = sınırsız). Kanal kısıtıyla birleştirme çağırandadır.
    /// </summary>
    public static (int MinStay, bool ClosedToArrival, bool ClosedToDeparture, bool StopSell, int MaxStay) RoomStayRules(
        IReadOnlyList<Room> members, DateOnly date, IReadOnlyCollection<StayRestriction> rules, IReadOnlyCollection<StayDayClosure> closures)
    {
        if (members.Count == 0) return (1, false, false, false, 0);
        var day = date.ToDateTime(TimeOnly.MinValue);
        var maxima = members.Select(m => StayRules.MaxNightsFor(rules, m.Id, day)).OfType<int>().ToList();
        return (members.Max(m => StayRules.MinNightsFor(rules, m.Id, day)),
            members.Any(m => StayRules.ArrivalClosed(closures, m.Id, day)),
            members.Any(m => StayRules.DepartureClosed(closures, m.Id, day)),
            members.Any(m => StayRules.StopSold(closures, m.Id, day)),
            maxima.Count == 0 ? 0 : maxima.Min());
    }

    public static decimal PriceFor(Room room, DateTime date)
    {
        var prices = room.RoomPricings.Where(p => p.StartDate.Date <= date && p.EndDate.Date >= date).Select(p => p.Price).Distinct().ToList();
        if (prices.Count > 1)
            throw new ChannexStagingException($"{room.RoomCode}: çakışan sezon fiyatlarını düzeltin.");
        return prices.Count == 1 ? prices[0] : room.BasePrice;
    }

    public static IReadOnlyList<ChannexAriBatch> Delta(IReadOnlyList<ChannexDay> current, IReadOnlyList<ChannexDay> previous, DateOnly today, bool full)
    {
        var old = previous.ToDictionary(d => (d.RoomTypeId, d.RatePlanId, d.Date));
        var available = new List<Cell>();
        var rates = new List<Cell>();
        var restrictions = new List<Cell>();
        foreach (var day in current.Where(d => d.Date >= today))
        {
            old.TryGetValue((day.RoomTypeId, day.RatePlanId, day.Date), out var before);
            // Stok oda tipine aittir: yalnız Standart gün taşır (ek planlar aynı oda tipini paylaşır, tekrar gönderilmez).
            if (day.LocalRatePlanId == null && (full || before == null || before.Availability != day.Availability))
            {
                var stock = (long)Math.Max(0, day.Availability);
                available.Add(new(day, "availability", stock.ToString(CultureInfo.InvariantCulture), stock));
            }
            // Boşaltılmış tip yalnız stok taşır; fiyat ve kısıt gönderilmez.
            if (day.StockOnly) continue;
            // Satışa kapalı plan yeniden açılınca (ya da kapanınca) ve boşaltılmış tip yeniden oda alınca o planın günü tam
            // gönderilir: fiyat ve kısıtlar.
            var fullDay = full || before != null && (before.PlanClosed != day.PlanClosed || before.StockOnly);
            // Invalid prices are reported by the planner; they must not prevent availability updates.
            if (HasValidRates(day) && (fullDay || before == null || before.Rate != day.Rate || !SameRates(before.Rates, day.Rates)))
                rates.Add(RateCell(day));
            if (day.MinStayArrival < 1) throw new ChannexStagingException("Minimum konaklama en az bir gece olmalıdır.");
            if (day.MaxStay < 0) throw new ChannexStagingException("En çok konaklama negatif olamaz.");
            // Konaklama kısıtları: tam gönderimde ve IVA'nın önceki değeri bilmediği günde (before == null) beş alanın hepsi,
            // varsayılanlar (1 / false / false / false / 0) dahil, açıkça gider. Channex'te IVA'nın bilmediği bir değer (eski
            // deneme, elle değişiklik, içerik senkronu sonrası sıfırlanmış anlık görüntü) ancak böyle onarılır. Artımlı gönderimde
            // yalnız değişen alan gider (varsayılana dönüş dahil). Sıkıştırma aynı değerli ardışık günleri tek satıra indirir.
            var explicitStay = fullDay || before == null;
            if (explicitStay || before!.MinStayArrival != day.MinStayArrival)
                restrictions.Add(new(day, "min_stay_arrival", $"min_stay_arrival:{day.MinStayArrival}", day.MinStayArrival));
            if (explicitStay || before!.ClosedToArrival != day.ClosedToArrival)
                restrictions.Add(new(day, "closed_to_arrival", $"closed_to_arrival:{day.ClosedToArrival}", day.ClosedToArrival));
            if (explicitStay || before!.ClosedToDeparture != day.ClosedToDeparture)
                restrictions.Add(new(day, "closed_to_departure", $"closed_to_departure:{day.ClosedToDeparture}", day.ClosedToDeparture));
            if (explicitStay || before!.StopSell != day.StopSell)
                restrictions.Add(new(day, "stop_sell", $"stop_sell:{day.StopSell}", day.StopSell));
            if (explicitStay || before!.MaxStay != day.MaxStay)
                restrictions.Add(new(day, "max_stay", $"max_stay:{day.MaxStay}", day.MaxStay));
        }
        var result = new List<ChannexAriBatch>();
        if (available.Count > 0) result.AddRange(SplitBatches("availability", Compress(available, false)));
        // Channex accepts rate and stay-rule changes in one restrictions request.
        // Keep a full sync to one availability call and one rates/restrictions call.
        if (rates.Count > 0 || restrictions.Count > 0)
            result.AddRange(SplitBatches("restrictions", Compress(rates.Concat(restrictions).ToList(), true)));
        return result;
    }

    // The HTTP client rejects JSON bodies at 9 MB. Measure the exact UTF-8 request shape it serializes,
    // then keep each FIFO outbox job below that bound. Ordinary hotels still produce two full-sync calls.
    private static IReadOnlyList<ChannexAriBatch> SplitBatches(string endpoint, List<Dictionary<string, object>> values)
    {
        const int limit = 9_000_000;
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(new { values = Array.Empty<object>() }).Length;
        var batches = new List<ChannexAriBatch>();
        var current = new List<Dictionary<string, object>>();
        var bytes = envelopeBytes;
        foreach (var value in values)
        {
            var rowBytes = JsonSerializer.SerializeToUtf8Bytes(value).Length;
            if (envelopeBytes + rowBytes >= limit)
                throw new ChannexStagingException("Tek bir Channex ARI kaydı 9 MB istek sınırını aşıyor.");
            if (bytes + rowBytes + (current.Count == 0 ? 0 : 1) >= limit)
            {
                batches.Add(new ChannexAriBatch(endpoint, current));
                current = new List<Dictionary<string, object>>();
                bytes = envelopeBytes;
            }
            bytes += rowBytes + (current.Count == 0 ? 0 : 1);
            current.Add(value);
        }
        if (current.Count > 0) batches.Add(new ChannexAriBatch(endpoint, current));
        return batches;
    }

    private sealed record Cell(ChannexDay Day, string Field, string Key, object Value);

    // per_room plans take a scalar `rate`; per_person plans take a `rates` array of {occupancy, rate} (never both).
    private static Cell RateCell(ChannexDay day)
    {
        if (day.Rates == null)
        {
            var minor = ToMinor(day.Rate!.Value);
            return new(day, "rate", "rate:" + minor.ToString(CultureInfo.InvariantCulture), minor);
        }
        var options = day.Rates.OrderBy(r => r.Occupancy).Select(r => (r.Occupancy, Minor: ToMinor(r.Rate))).ToList();
        return new(day, "rates",
            "rates:" + string.Join(",", options.Select(o => $"{o.Occupancy.ToString(CultureInfo.InvariantCulture)}={o.Minor.ToString(CultureInfo.InvariantCulture)}")),
            options.Select(o => new Dictionary<string, object> { ["occupancy"] = o.Occupancy, ["rate"] = o.Minor }).ToList());
    }

    private static bool SameRates(IReadOnlyList<ChannexOccupancyRate>? first, IReadOnlyList<ChannexOccupancyRate>? second) =>
        first == null ? second == null : second != null && first.SequenceEqual(second);

    private static List<Dictionary<string, object>> Compress(List<Cell> cells, bool rates)
    {
        var result = new List<Dictionary<string, object>>();
        foreach (var group in cells.GroupBy(x => (x.Day.PropertyId, Id: rates ? x.Day.RatePlanId : x.Day.RoomTypeId, x.Field)))
        {
            Dictionary<string, object>? row = null;
            Cell? last = null;
            foreach (var cell in group.OrderBy(x => x.Day.Date))
            {
                if (row != null && last!.Key == cell.Key && last.Day.Date.AddDays(1) == cell.Day.Date)
                    row["date_to"] = cell.Day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                else
                {
                    row = new() { ["property_id"] = group.Key.PropertyId, [rates ? "rate_plan_id" : "room_type_id"] = group.Key.Id,
                        ["date_from"] = cell.Day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["date_to"] = cell.Day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        [cell.Field] = cell.Value };
                    result.Add(row);
                }
                last = cell;
            }
        }
        return result;
    }
}
