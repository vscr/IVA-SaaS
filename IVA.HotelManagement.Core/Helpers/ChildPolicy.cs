using System.Globalization;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Çocuk yaş bandının ücret tipi.</summary>
public enum ChildFeeKind
{
    /// <summary>Ücretsiz.</summary>
    Free = 0,
    /// <summary>Odanın ek kişi gecelik ücretinin yüzdesi (gecelik).</summary>
    Percent = 1,
    /// <summary>Sabit gecelik tutar (TL), tüm odalarda aynı.</summary>
    Fixed = 2
}

/// <summary>
/// Yaş bandı: bir önceki bandın üst yaşından sonraki yaştan <see cref="MaxAge"/>'e kadar (dahil).
/// İlk bant 0 yaşından başlar.
/// </summary>
public sealed record ChildBand(int MaxAge, ChildFeeKind Kind, decimal Amount);

/// <summary>
/// Çocuk yaş bantları ve bant başına ücret her otelin kendi site ayarıdır.
/// Son bandın üst yaşından büyük çocuk yetişkin sayılır
/// (kişi sayısına eklenir). Bant içindeki her çocuk — ücretli ya da ücretsiz — odanın çocuk limitinden
/// (<c>Room.MaxChildren</c>) düşer. Çocuk ücretini yalnız bu sınıf hesaplar (<see cref="Fee"/>); ekran ve kayıt
/// aynı hesaptan geçer. Ayar yoksa eski tek eşik (<c>child_free_age</c>) tek ücretsiz banda dönüşür: davranış değişmez.
/// Rezervasyonda yalnız çocukların yaşları saklanır (<c>Reservation.ChildAges</c>); ücret toplam fiyata girer.
/// </summary>
public sealed class ChildPolicy
{
    public const string BandsKey = "child_policy_bands";
    /// <summary>03.10.2026 öncesi tek eşik: bu yaşın ALTI ücretsiz çocuk. Bant ayarı yoksa okunur.</summary>
    public const string LegacyFreeAgeKey = "child_free_age";
    public const string LegacyMaxAgeKey = "child_max_age";

    public const int MaxAgeLimit = 17;
    public const int MaxBands = 5;
    public const int DefaultFreeAge = 7;

    public IReadOnlyList<ChildBand> Bands { get; }

    private ChildPolicy(IReadOnlyList<ChildBand> bands) => Bands = bands;

    /// <summary>Çocuk sayılan en büyük yaş; bundan büyüğü yetişkindir.</summary>
    public int MaxChildAge => Bands[^1].MaxAge;

    /// <summary>Yetişkin sayılan ilk yaş.</summary>
    public int AdultFromAge => MaxChildAge + 1;

    /// <summary>Tüm bantlar ücretsizse çocuk fiyatı hiç etkilemez.</summary>
    public bool IsAllFree => Bands.All(b => b.Kind == ChildFeeKind.Free || b.Amount <= 0);

    public static ChildPolicy Default { get; } = new(new[] { new ChildBand(DefaultFreeAge - 1, ChildFeeKind.Free, 0) });

    /// <summary>Bandın alt yaşı (ilk bant 0).</summary>
    public int MinAgeOf(int index) => index == 0 ? 0 : Bands[index - 1].MaxAge + 1;

    public ChildBand? BandFor(int age)
    {
        if (age < 0) return null;
        foreach (var band in Bands)
            if (age <= band.MaxAge) return band;
        return null;
    }

    public bool IsChildAge(int age) => BandFor(age) != null;

    /// <summary>Bir çocuğun gecelik ücreti. Yüzde, odanın ek kişi gecelik ücretinden.</summary>
    public decimal NightlyFee(int age, decimal extraGuestPrice)
    {
        var band = BandFor(age);
        if (band == null) return 0;
        return band.Kind switch
        {
            ChildFeeKind.Percent => Math.Max(0, extraGuestPrice) * band.Amount / 100m,
            ChildFeeKind.Fixed => band.Amount,
            _ => 0
        };
    }

    /// <summary>Çocukların konaklama boyunca toplam ücreti (kuruşa yuvarlı). Bant dışı yaş ücretsiz sayılmaz — çağıran doğrular.</summary>
    public decimal Fee(IEnumerable<int>? ages, decimal extraGuestPrice, int nights)
    {
        if (ages == null || nights <= 0) return 0;
        return Math.Round(ages.Sum(a => NightlyFee(a, extraGuestPrice)) * nights, 2, MidpointRounding.AwayFromZero);
    }

    public static ChildPolicy FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var parsed = TryParse(settings.GetValueOrDefault(BandsKey));
        if (parsed != null) return parsed;

        var legacy = settings.GetValueOrDefault(LegacyFreeAgeKey);
        if (int.TryParse(legacy?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var freeAge)
            && freeAge >= 1 && freeAge <= MaxAgeLimit + 1)
            return new ChildPolicy(new[] { new ChildBand(freeAge - 1, ChildFeeKind.Free, 0) });
        // IVA-SaaS previously stored an inclusive child age limit. Preserve that
        // threshold until an explicit band policy is configured for the tenant.
        if (int.TryParse(settings.GetValueOrDefault(LegacyMaxAgeKey)?.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var maxAge) && maxAge >= 0 && maxAge <= MaxAgeLimit)
            return new ChildPolicy(new[] { new ChildBand(maxAge, ChildFeeKind.Free, 0) });
        return Default;
    }

    public static async Task<ChildPolicy> LoadAsync(ISiteSettingService settings) =>
        FromSettings(await settings.GetAllAsync());

    /// <summary>
    /// Bantları doğrular: 1–<see cref="MaxBands"/> bant, üst yaşlar artan ve 0–<see cref="MaxAgeLimit"/>,
    /// yüzde 0–100, sabit tutar ≥ 0. Hata varsa Türkçe mesaj döner (yalnız panelde gösterilir).
    /// </summary>
    public static (ChildPolicy? Policy, string? Error) Create(IEnumerable<ChildBand> bands)
    {
        var list = bands.ToList();
        if (list.Count == 0) return (null, "En az bir yaş bandı girin.");
        if (list.Count > MaxBands) return (null, $"En fazla {MaxBands} yaş bandı girilebilir.");

        var previous = -1;
        var normalized = new List<ChildBand>();
        foreach (var band in list)
        {
            if (band.MaxAge < 0 || band.MaxAge > MaxAgeLimit)
                return (null, $"Bandın üst yaşı 0–{MaxAgeLimit} arasında olmalı.");
            if (band.MaxAge <= previous)
                return (null, "Bantların üst yaşları küçükten büyüğe sıralı ve farklı olmalı.");
            if (!Enum.IsDefined(band.Kind))
                return (null, "Geçersiz ücret tipi.");
            if (band.Amount < 0 || (band.Kind == ChildFeeKind.Percent && band.Amount > 100))
                return (null, band.Kind == ChildFeeKind.Percent ? "Yüzde 0–100 arasında olmalı." : "Tutar negatif olamaz.");

            normalized.Add(band with { Amount = band.Kind == ChildFeeKind.Free ? 0 : Math.Round(band.Amount, 2) });
            previous = band.MaxAge;
        }
        return (new ChildPolicy(normalized), null);
    }

    // Ayar biçimi: "6:free;11:percent:50;14:fixed:300" (invariant). Okunamayan ayar yok sayılır (null).
    public string Serialize() => string.Join(";", Bands.Select(b => b.Kind switch
    {
        ChildFeeKind.Free => $"{b.MaxAge}:free",
        ChildFeeKind.Percent => $"{b.MaxAge}:percent:{b.Amount.ToString("0.##", CultureInfo.InvariantCulture)}",
        _ => $"{b.MaxAge}:fixed:{b.Amount.ToString("0.##", CultureInfo.InvariantCulture)}"
    }));

    public static ChildPolicy? TryParse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var bands = new List<ChildBand>();
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = part.Split(':', StringSplitOptions.TrimEntries);
            if (fields.Length < 2 || !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxAge))
                return null;
            var kind = fields[1].ToLowerInvariant() switch
            {
                "free" => ChildFeeKind.Free,
                "percent" => ChildFeeKind.Percent,
                "fixed" => ChildFeeKind.Fixed,
                _ => (ChildFeeKind?)null
            };
            if (kind == null) return null;
            decimal amount = 0;
            if (kind != ChildFeeKind.Free
                && (fields.Length < 3 || !decimal.TryParse(fields[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)))
                return null;
            bands.Add(new ChildBand(maxAge, kind.Value, amount));
        }
        return Create(bands).Policy;
    }

    /// <summary>
    /// Panel/acente formundaki yaşları doğrular (Türkçe hata ya da <c>null</c>). <paramref name="allowMissing"/>:
    /// yaşları hiç girilmemiş eski kayıt, çocuk sayısı değişmeden yaşsız kaydedilebilir.
    /// </summary>
    public string? ValidateAgesTr(IReadOnlyList<int>? ages, int count, bool allowMissing = false)
    {
        var list = ages ?? Array.Empty<int>();
        if (list.Count == 0 && (count == 0 || allowMissing)) return null;
        if (list.Count != count) return "Her çocuğun yaşını seçin.";
        if (list.Any(a => !IsChildAge(a)))
            return $"Çocuk yaşı 0–{MaxChildAge} arasında olmalı; {AdultFromAge} yaş ve üzeri kişi sayısına eklenir.";
        return null;
    }

    /// <summary>
    /// Çoklu odada yaşları odalara böler: verilen sırayla, her odaya <paramref name="countsPerRoom"/> kadar
    /// (GuestDistribution'ın çocuk dağıtımı). Toplam tutmuyorsa <see cref="ArgumentException"/>.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<int>> SplitAges(IReadOnlyList<int> ages, IReadOnlyList<int> countsPerRoom)
    {
        if (countsPerRoom.Sum() != ages.Count)
            throw new ArgumentException("Çocuk yaşı sayısı dağıtımla tutmuyor.", nameof(ages));
        var result = new List<IReadOnlyList<int>>();
        var index = 0;
        foreach (var count in countsPerRoom)
        {
            result.Add(ages.Skip(index).Take(count).ToList());
            index += count;
        }
        return result;
    }

    /// <summary>Rezervasyonda saklanan yaş listesi: "3,8". Boş → boş liste; okunamayan değer → <c>null</c>.</summary>
    public static IReadOnlyList<int>? ParseAges(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Array.Empty<int>();
        var ages = new List<int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var age) || age < 0 || age > MaxAgeLimit)
                return null;
            ages.Add(age);
        }
        return ages;
    }

    public static string? FormatAges(IEnumerable<int>? ages)
    {
        var list = ages?.ToList();
        return list is { Count: > 0 } ? string.Join(",", list.Select(a => a.ToString(CultureInfo.InvariantCulture))) : null;
    }

    /// <summary>Panelde bant metni: "0–6 yaş: ücretsiz", "7–11 yaş: ek kişi ücreti × %50 / gece", "12–14 yaş: 300 ₺ / gece".</summary>
    public string DescribeBandTr(int index)
    {
        var b = Bands[index];
        var min = MinAgeOf(index);
        var range = min == b.MaxAge ? $"{min} yaş" : $"{min}–{b.MaxAge} yaş";
        var fee = b.Kind switch
        {
            ChildFeeKind.Percent => $"ek kişi ücreti × %{b.Amount.ToString("0.##", CultureInfo.GetCultureInfo("tr-TR"))} / gece",
            ChildFeeKind.Fixed => $"{MoneyFormat.Display(b.Amount)} ₺ / gece",
            _ => "ücretsiz"
        };
        return $"{range}: {fee}";
    }
}
