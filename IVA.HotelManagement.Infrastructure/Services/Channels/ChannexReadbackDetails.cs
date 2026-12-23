using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public enum ChannexReadbackCellStatus { Matched, ExpectedDefault, Missing, Unreadable, Mismatch, Unattributed, Withheld, NotApplicable,
    /// <summary>stop_sell beklenen false, okunan true; gecenin stoğu 0 (Channex bu durumda true okur). Uyuşmazlık sayılmaz.</summary>
    ClosedByStock,
    /// <summary>per_person planın ana dışı kişi fiyatı: gönderildi, ancak Channex okumada yalnız ana kişi fiyatını gösterir.</summary>
    HiddenByApi }

/// <summary>Only local mapping labels and validated numeric/boolean values; never a raw provider response.</summary>
public sealed record ChannexReadbackCell(DateOnly Date, string RoomTypeId, string RoomTypeTitle, string RatePlanId,
    string Field, int? Occupancy, string Expected, string? Actual, ChannexReadbackCellStatus Status, string Explanation)
{
    public string StatusText => Status switch
    {
        ChannexReadbackCellStatus.Matched => "Eşleşti",
        ChannexReadbackCellStatus.ExpectedDefault => "Varsayılan kabul edildi",
        ChannexReadbackCellStatus.Missing => "Yanıtta yok",
        ChannexReadbackCellStatus.Unreadable => "Okunamadı",
        ChannexReadbackCellStatus.Mismatch => "Uyuşmuyor",
        ChannexReadbackCellStatus.Unattributed => "Kişi eşleşmesi yok",
        ChannexReadbackCellStatus.Withheld => "Fiyat gönderilmedi",
        ChannexReadbackCellStatus.ClosedByStock => "Stok 0, satış kapalı",
        ChannexReadbackCellStatus.HiddenByApi => "Gönderildi, API'den okunamıyor",
        _ => "Karşılaştırılmadı"
    };
    public bool NeedsAttention => Status is not (ChannexReadbackCellStatus.Matched
        or ChannexReadbackCellStatus.ExpectedDefault or ChannexReadbackCellStatus.NotApplicable
        or ChannexReadbackCellStatus.ClosedByStock or ChannexReadbackCellStatus.HiddenByApi);
}

/// <summary>Transient evidence of one manual read-back. No EF entity or persisted schema is involved.</summary>
public sealed record ChannexReadbackDetails(DateTime CheckedAt, ChannexEnvironment Environment, string PropertyId,
    IReadOnlyList<ChannexReadbackCell> Cells, int TotalCells, int MatchedCells, int DefaultCells, int AttentionCells)
{
    public const int MaxDisplayedCells = 500;
    public int OmittedCells => TotalCells - Cells.Count;
    public int NotApplicableCells => TotalCells - MatchedCells - DefaultCells - AttentionCells;
}

public sealed partial class ChannexSyncService
{
    private async Task<ChannexReadbackDetails> ReadbackDetailsAsync(int connectionId, DateTime checkedAt,
        IReadOnlyList<ChannexDay> days, JsonElement availability, JsonElement rates, JsonElement restrictions,
        HashSet<string> withheld, Func<ChannexDay, int?> primaryOccupancy, CancellationToken ct)
    {
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        var titles = await ReadbackTypeTitlesAsync(connectionId, ct);
        // Satılan IVA planlarının satırları "Oda tipi · Plan adı" olarak etiketlenir (silinmiş plan: "#kimlik").
        var localPlanIds = days.Where(d => d.LocalRatePlanId != null).Select(d => d.LocalRatePlanId!.Value).Distinct().ToList();
        var planNames = localPlanIds.Count == 0 ? new Dictionary<int, string>()
            : await db.RatePlans.AsNoTracking().Where(p => localPlanIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        var mismatches = new List<ChannexReadbackCell>();
        var attention = new List<ChannexReadbackCell>();
        var other = new List<ChannexReadbackCell>();
        var total = 0; var matched = 0; var defaults = 0; var attentionCount = 0;
        foreach (var day in days)
        {
            var date = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var title = titles.GetValueOrDefault(day.RoomTypeId, day.RoomTypeId);
            if (day.LocalRatePlanId is { } localPlan)
                title += " · " + planNames.GetValueOrDefault(localPlan, $"Fiyat planı #{localPlan}");
            void Add(string field, int? occupancy, string expected, string? actual, ChannexReadbackCellStatus status, string explanation = "")
            {
                var cell = new ChannexReadbackCell(day.Date, day.RoomTypeId, title, day.RatePlanId,
                    field, occupancy, expected, actual, status, explanation);
                total++;
                if (status is ChannexReadbackCellStatus.Matched or ChannexReadbackCellStatus.ClosedByStock) matched++;
                if (status == ChannexReadbackCellStatus.ExpectedDefault) defaults++;
                if (cell.NeedsAttention) attentionCount++;
                var list = status == ChannexReadbackCellStatus.Mismatch ? mismatches : cell.NeedsAttention ? attention : other;
                if (list.Count < ChannexReadbackDetails.MaxDisplayedCells) list.Add(cell);
            }

            // Stok oda tipine aittir: Standart satırında bir kez karşılaştırılır.
            if (day.LocalRatePlanId == null)
            {
                var stock = ReadbackValue(availability, day.RoomTypeId, date);
                var hasStock = stock.ValueKind == JsonValueKind.Number && stock.TryGetInt32(out _);
                Add("Stok", null, day.Availability.ToString(CultureInfo.InvariantCulture),
                    hasStock ? stock.GetInt32().ToString(CultureInfo.InvariantCulture) : null,
                    !hasStock ? stock.ValueKind == JsonValueKind.Undefined ? ChannexReadbackCellStatus.Missing : ChannexReadbackCellStatus.Unreadable
                        : stock.GetInt32() == day.Availability ? ChannexReadbackCellStatus.Matched : ChannexReadbackCellStatus.Mismatch);
            }

            if (day.StockOnly)
            {
                Add("Konaklama kısıtları ve fiyat", null, "—", null, ChannexReadbackCellStatus.NotApplicable,
                    "Bu oda tipinde aktif oda yok: yalnız stok 0 gönderilir ve doğrulanır; kısıt ve fiyat gönderilmez.");
                continue;
            }
            var stay = ReadbackValue(restrictions, day.RatePlanId, date);
            var zeroStock = ZeroStock(availability, day, date);
            foreach (var (key, label, expected, isDefault) in new[]
            {
                ("min_stay_arrival", "En az gece", (object)day.MinStayArrival, day.MinStayArrival == 1),
                ("closed_to_arrival", "Giriş kısıtı", (object)day.ClosedToArrival, !day.ClosedToArrival),
                ("closed_to_departure", "Çıkış kısıtı", (object)day.ClosedToDeparture, !day.ClosedToDeparture),
                ("stop_sell", "Satış durdurma", (object)day.StopSell, !day.StopSell),
                ("max_stay", "En çok gece", (object)day.MaxStay, day.MaxStay == 0)
            })
            {
                var exists = stay.ValueKind == JsonValueKind.Object && stay.TryGetProperty(key, out _);
                var value = exists ? stay.GetProperty(key) : default;
                object? actual = key == "max_stay" ? ReadMaxStay(value)
                    : expected is int
                    ? value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var nights) ? nights : null
                    : value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
                var status = !exists ? isDefault && stay.ValueKind == JsonValueKind.Object
                        ? ChannexReadbackCellStatus.ExpectedDefault : ChannexReadbackCellStatus.Missing
                    : actual == null ? ChannexReadbackCellStatus.Unreadable
                    : expected.Equals(actual) ? ChannexReadbackCellStatus.Matched
                    // Stoğu 0 olan gecede Channex stop_sell'i true okur (bkz. ZeroStock); satış zaten kapalıdır.
                    : key == "stop_sell" && actual is true && zeroStock ? ChannexReadbackCellStatus.ClosedByStock
                    : ChannexReadbackCellStatus.Mismatch;
                Add(label, null, ReadbackText(expected), actual == null ? null : ReadbackText(actual), status,
                    status == ChannexReadbackCellStatus.ExpectedDefault
                        ? "Alan yanıtta yok; mevcut doğrulama kuralı beklenen varsayılanı kabul etti. Doğrudan geri okuma kanıtı değildir."
                    : status == ChannexReadbackCellStatus.ClosedByStock
                        ? "Bu gecede stok 0; Channex satış durdurmayı bu durumda kapalı okur. Satış zaten kapalı olduğundan uyuşmazlık sayılmadı."
                    : "");
            }

            if (day.Rate == null)
            {
                Add("Fiyat", null, "—", null, withheld.Contains(day.RatePlanId)
                    ? ChannexReadbackCellStatus.Withheld : ChannexReadbackCellStatus.NotApplicable,
                    withheld.Contains(day.RatePlanId) ? "Fiyat yapısı koruması nedeniyle gönderilmeyen fiyat doğrulanmadı (rate_structure)."
                        : day.PlanClosed ? "Plan OTA'da satışa kapalı (stop_sell); fiyat gönderilmez."
                        : "Bu oda tipi için karşılaştırılacak fiyat yok.");
                continue;
            }
            var price = ReadbackValue(rates, day.RatePlanId, date);
            var isObject = price.ValueKind == JsonValueKind.Object;
            if (day.Rates == null)
            {
                var hasRate = isObject && price.TryGetProperty("rate", out var raw) && TryMajor(raw, out _);
                var actual = hasRate ? ReadRate(price) : (decimal?)null;
                Add("Fiyat", null, ReadbackMoney(day.Rate.Value), actual is { } v ? ReadbackMoney(v) : null,
                    actual == null ? isObject ? ChannexReadbackCellStatus.Unreadable : ChannexReadbackCellStatus.Missing
                        : actual == day.Rate ? ChannexReadbackCellStatus.Matched : ChannexReadbackCellStatus.Mismatch);
                continue;
            }
            var read = isObject ? ReadOccupancyRates(price) : [];
            if (read.Count > 0)
            {
                foreach (var expected in day.Rates)
                {
                    var found = read.TryGetValue(expected.Occupancy, out var actual);
                    Add("Kişi fiyatı", expected.Occupancy, ReadbackMoney(expected.Rate), found ? ReadbackMoney(actual) : null,
                        !found ? ChannexReadbackCellStatus.Missing
                            : expected.Rate == actual ? ChannexReadbackCellStatus.Matched : ChannexReadbackCellStatus.Mismatch,
                        found ? "" : "Bu kişi sayısına ait okunabilir fiyat bulunmadı; alan eksik veya biçimi desteklenmiyor.");
                }
                foreach (var extra in read.Where(r => day.Rates.All(e => e.Occupancy != r.Key)))
                    Add("Kişi fiyatı", extra.Key, "Bu kişi sayısı beklenmiyor", ReadbackMoney(extra.Value), ChannexReadbackCellStatus.Mismatch);
            }
            else if ((isObject ? ReadRate(price) : null) is { } primaryRead && primaryOccupancy(day) is { } primary
                && PrimaryRate(day, primary) is { } primaryRate)
            {
                // Channex per_person planı tek fiyatla okur: bu, planın ana kişi sayısının fiyatıdır ve yalnız onunla
                // karşılaştırılır. Diğer kişi fiyatları gönderildi ama API okumada göstermiyor.
                Add("Kişi fiyatı", primary, ReadbackMoney(primaryRate), ReadbackMoney(primaryRead),
                    primaryRead == primaryRate ? ChannexReadbackCellStatus.Matched : ChannexReadbackCellStatus.Mismatch,
                    "Channex kişi başı planı okumada tek fiyat döndürür; bu fiyat planın ana kişi sayısıyla karşılaştırıldı.");
                foreach (var expected in day.Rates.Where(r => r.Occupancy != primary))
                    Add("Kişi fiyatı", expected.Occupancy, ReadbackMoney(expected.Rate), null, ChannexReadbackCellStatus.HiddenByApi,
                        "Gönderildi; Channex okumada yalnız ana kişi sayısının fiyatını gösterdiği için bu fiyat API'den okunamıyor.");
            }
            else
            {
                var scalar = isObject ? ReadRate(price) : null;
                if (scalar is { } value)
                    Add("Tek fiyat (kişi eşleşmesi yok)", null, "IVA kişi fiyatlarından biri", ReadbackMoney(value),
                        day.Rates.Any(r => r.Rate == value) ? ChannexReadbackCellStatus.Unattributed : ChannexReadbackCellStatus.Mismatch,
                        "Okunan tek fiyat desteklenen kişi kırılımıyla eşleştirilemedi; kişi bazında eşleşme kanıtlamaz.");
                foreach (var expected in day.Rates)
                    Add("Kişi fiyatı", expected.Occupancy, ReadbackMoney(expected.Rate), null,
                        scalar != null ? ChannexReadbackCellStatus.Unattributed
                            : isObject ? ChannexReadbackCellStatus.Unreadable : ChannexReadbackCellStatus.Missing,
                        scalar != null ? "Kişi kırılımıyla eşleştirilemeyen tek fiyat bu satıra atanmadı."
                            : "Bu kişi sayısına ait okunabilir fiyat bulunmadı.");
            }
        }
        var cells = mismatches.Concat(attention).Concat(other).Take(ChannexReadbackDetails.MaxDisplayedCells).ToArray();
        return new(checkedAt, Options.Environment, propertyId, cells, total, matched, defaults, attentionCount);
    }

    /// <summary>Etkin eşlenmiş tiplerin uzak oda tipi kimliği → yerel başlık (özette ve ayrıntıda tipi tanıtmak için).</summary>
    private async Task<Dictionary<string, string>> ReadbackTypeTitlesAsync(int connectionId, CancellationToken ct)
    {
        var propertyId = Guid.Parse(Options.PropertyId).ToString("D");
        var labels = await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.IsActive && t.ChannelPropertyMapping.ChannelConnectionId == connectionId
                && t.ChannelPropertyMapping.ExternalPropertyId == propertyId && t.ExternalRoomTypeId != null)
            .Select(t => new { t.ExternalRoomTypeId, t.Title }).ToListAsync(ct);
        return labels.GroupBy(t => t.ExternalRoomTypeId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Title, StringComparer.OrdinalIgnoreCase);
    }

    private static JsonElement ReadbackValue(JsonElement response, string id, string date) =>
        response.ValueKind == JsonValueKind.Object && response.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty(id, out var item) && item.ValueKind == JsonValueKind.Object && item.TryGetProperty(date, out var value)
                ? value : default;

    private static decimal? ReadRate(JsonElement actual) =>
        actual.TryGetProperty("rate", out var raw) && TryMajor(raw, out var value) ? value : null;
    private static string ReadbackMoney(decimal value) => value.ToString("#,0.00##########################", CultureInfo.GetCultureInfo("tr-TR")) + " TL";
    private static string ReadbackText(object value) => value is bool flag ? flag ? "Kapalı" : "Açık" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
