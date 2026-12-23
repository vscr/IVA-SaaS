using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Web.Models;

// Fiyatlar sayfası (/Admin/Prices, 23.11.2026): fiyatın tek yeri. Yukarıdan aşağıya 1) Gecelik fiyat (oda tipi ya da tipsiz oda
// başına tek satır), 2) Sezonlar (ad + tarih bir kez, her tip için fiyat; altında katlı "Satışa kapatma ve en az gece"),
// 3) Seçenekler (Standart + ek seçenekler, 3 adımlı form), 4) Fiyatı dene (yazmaz). Reddedilen gönderim aynı sayfayı girilen
// değerler ve alan hatalarıyla yeniden çizer (PricesPageBuilder). Bölümler izne göre gösterilir.
public sealed class PricesPageViewModel
{
    public bool CanViewRooms { get; init; }
    public bool CanEditRooms { get; init; }
    public bool CanViewPricing { get; init; }
    public bool CanEditPricing { get; init; }

    /// <summary>Görünen bölümlerin sıra numarası (0 = bölüm yok): gecelik fiyat, sezonlar, seçenekler.</summary>
    public int NightlyNo => CanViewRooms ? 1 : 0;
    public int SeasonNo => CanViewPricing ? NightlyNo + 1 : 0;
    public int OptionNo => CanViewPricing ? SeasonNo + 1 : 0;

    // ---- 1. Gecelik fiyat ----
    public List<NightlyRow> Nightly { get; init; } = [];
    public IReadOnlyList<NightlyPriceError> NightlyErrors { get; init; } = [];
    public string? NightlyError(int row, string field) =>
        NightlyErrors.FirstOrDefault(e => e.Row == row && e.Field == field)?.Message;

    // ---- 2. Sezonlar ----
    public List<PricingTarget> Targets { get; init; } = [];
    public List<SeasonCard> Seasons { get; init; } = [];
    /// <summary>Reddedilen sezon formu (yeni ya da düzenlenen kart); null = bütün formlar kayıtlı değerlerle.</summary>
    public SeasonFormState? PostedSeason { get; init; }

    // Satışa kapatma ve en az gece (eski Sezon ve takvim formu, davranış aynı).
    public List<BulkCalendarRowDto> RestrictionRows { get; init; } = [];
    public IReadOnlyList<string> RestrictionErrors { get; init; } = [];
    public List<StayRestrictionListDto> StayRules { get; init; } = [];
    public List<StayDayClosureListDto> DayClosures { get; init; } = [];
    public bool RestrictionsOpen => RestrictionErrors.Count > 0 || RestrictionRows.Count > 0;

    // ---- 3. Seçenekler ----
    public RatePlanPageViewModel? Options { get; init; }

    // ---- 4. Fiyatı dene ----
    public List<ActiveRatePlan> ActivePlans { get; init; } = [];
    public PriceCheckRequest? CheckRequest { get; init; }
    public PriceCheckResult? Check { get; init; }

    public SeasonFormState SeasonForm(string key, SeasonCard? card) =>
        PostedSeason is { } posted && posted.FormKey == key ? posted : SeasonFormState.From(key, card, Targets);
}

/// <summary>Gecelik fiyat tablosunun satırı: oda tipi (tipin aktif oda sayısı ve adları) ya da tipsiz oda.</summary>
public sealed record NightlyRow(int? TypeId, int? RoomId, string Name, string? Code, IReadOnlyList<string> RoomNames, int Capacity,
    decimal BasePrice, int BaseGuestCount, decimal ExtraGuestPrice, bool PriceIncludesBreakfast)
{
    public bool IsType => TypeId != null;
    public string Key => IsType ? "t" + TypeId : "r" + RoomId;
}

/// <summary>
/// Sezon kartı: aynı ad ve tarih aralığındaki bütün tip/oda kayıtları ("Yaz · 1 Haz – 31 Ağu · Bungalov 2.800 ₺ · ...").
/// <see cref="Key"/> kartın bütün kayıt kimlikleri (virgüllü): silme ve düzenleme kartın bütün kayıtlarıyla çalışır.
/// </summary>
public sealed record SeasonCard(string? Name, DateTime StartDate, DateTime EndDate, IReadOnlyList<SeasonGroup> Lines)
{
    public IReadOnlyList<int> PricingIds => Lines.SelectMany(l => l.PricingIds).Distinct().OrderBy(id => id).ToList();
    public string Key => string.Join(",", PricingIds);
    public bool Differs => Lines.Any(l => l.Differs) || Lines.GroupBy(l => l.Target.Key).Any(g => g.Count() > 1);

    /// <summary>
    /// Kartın satırları hedef (tip / tipsiz oda) başına, mevcut gruplamadan (yeniden hesap yok). Tipin odalarında fiyat farklıysa
    /// ya da sezon bazı odalarda yoksa kart tek kısa eşleştirme yazar: "Deniz Manzaralı: 3.600 ₺ (201, 202) · 3.900 ₺ (203)",
    /// "203: sezon yok".
    /// </summary>
    public IReadOnlyList<SeasonTargetPrices> ByTarget => Lines.GroupBy(l => l.Target.Key)
        .Select(g =>
        {
            var target = g.First().Target;
            var prices = g.Select(l => new SeasonRoomPrice(l.Price, l.RoomNames.Select(n => SeasonTargetPrices.RoomLabel(target, n)).ToList())).ToList();
            // Hiçbir satırda olmayan oda = sezonun o odada olmadığı oda (her satırın "eksik" listesinde).
            var none = g.Select(l => (IEnumerable<string>)l.MissingRoomNames).Aggregate((a, b) => a.Intersect(b))
                .Select(n => SeasonTargetPrices.RoomLabel(target, n)).ToList();
            return new SeasonTargetPrices(target, prices, none);
        }).ToList();
}

/// <summary>Sezon kartında bir hedefin fiyatları: tek fiyat (bütün odalar) ya da oda gruplarıyla eşleştirme.</summary>
public sealed record SeasonTargetPrices(PricingTarget Target, IReadOnlyList<SeasonRoomPrice> Prices, IReadOnlyList<string> NoSeasonRooms)
{
    /// <summary>Tipin odalarında fiyat farklı ya da sezon bazı odalarda yok.</summary>
    public bool Split => Prices.Count > 1 || NoSeasonRooms.Count > 0;

    /// <summary>Oda adı tip adıyla başlıyorsa kısaltılır ("Deniz Manzaralı Oda 102" → "102"); tip adı zaten satırın başında.</summary>
    public static string RoomLabel(PricingTarget target, string roomName)
    {
        var name = roomName.Trim();
        var type = target.Name.Trim();
        if (!target.IsType || type.Length == 0 || name.Length <= type.Length
            || !name.StartsWith(type, StringComparison.CurrentCultureIgnoreCase) || !Separators.Contains(name[type.Length])) return name;
        var rest = name[type.Length..].TrimStart(Separators).Trim();
        return rest.Length == 0 ? name : rest;
    }

    private static readonly char[] Separators = [' ', '-', '–', '·', ':'];
}

public sealed record SeasonRoomPrice(decimal Price, IReadOnlyList<string> Rooms);

/// <summary>Sezon formu (Views/Admin/Prices/_SeasonForm.cshtml): değerler, hedefler ve alan kimliklerinin öneki.</summary>
public sealed record SeasonFormView(SeasonFormState State, IReadOnlyList<PricingTarget> Targets, string Prefix)
{
    public bool IsNew => State.FormKey == SeasonFormState.New;
}

/// <summary>Sezon formunun değerleri ve hataları. Fiyatlar hedef anahtarına göre (t12, r5); boş = o satıra sezon yazılmaz.</summary>
public sealed class SeasonFormState
{
    public const string New = "new";
    public string FormKey { get; init; } = New;
    public string? Name { get; init; }
    public DateTime? StartDate { get; init; }
    public DateTime? EndDate { get; init; }
    public Dictionary<string, string?> Prices { get; init; } = new();
    public Dictionary<string, string> Errors { get; init; } = new();
    public List<string> FormErrors { get; init; } = [];
    /// <summary>Başka bir kayıtlı sezonla çakıştı: "çakışan günler bu sezonun olsun" kutusu gösterilir.</summary>
    public bool NeedsReplace { get; init; }
    public bool ReplaceOverlaps { get; init; }
    public bool HasErrors => Errors.Count > 0 || FormErrors.Count > 0;
    public string? Error(string field) => Errors.GetValueOrDefault(field);

    public static SeasonFormState From(string key, SeasonCard? card, IReadOnlyList<PricingTarget> targets)
    {
        var prices = new Dictionary<string, string?>();
        if (card != null)
            foreach (var line in card.Lines)
                prices.TryAdd(line.Target.Key, line.Price.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        return new SeasonFormState { FormKey = key, Name = card?.Name, StartDate = card?.StartDate, EndDate = card?.EndDate, Prices = prices };
    }
}
