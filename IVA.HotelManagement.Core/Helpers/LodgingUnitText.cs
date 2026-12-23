using System.Globalization;
using IVA.HotelManagement.Core.Constants;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafir sitesinde katalog başlığı ve birim adı, işletme türüne göre (docs/GUEST_ROOM_CARDS.md §4): bungalov tesisinde
/// "Bungalovlarımız" / "2 bungalov", villada "Villalarımız", apartta "Dairelerimiz", kampta "Konaklama seçeneklerimiz".
/// Tek kaynak budur; görünümler <see cref="LodgingLabels"/> üzerinden okur, ayrı switch yazılmaz.
/// <para>
/// Çeviri anahtarları tür başına ayrıdır (<c>rooms.title.{tür}</c>, <c>rooms.unit.{tür}</c>; seed: LanguageSeedData) ve
/// panelin çeviri ekranında düzenlenebilir. Öncelik: otel genel anahtarı (<c>rooms.title</c>, <c>home.rooms.title</c>,
/// <c>nav.rooms</c>, sihirbaz sayaçları) seed'deki varsayılandan farklı bir metinle değiştirdiyse o metin kazanır;
/// değiştirmediyse türün metni. Çeviriler tenant satırlarıdır (ayrı "override" tablosu yok), bu yüzden "değiştirilmiş"
/// seed varsayılanıyla karşılaştırılarak anlaşılır (<see cref="GenericDefaults"/>).
/// </para>
/// </summary>
public static class LodgingUnitText
{
    public const string TitleKeyPrefix = "rooms.title.";
    public const string UnitKeyPrefix = "rooms.unit.";

    public static string TitleKey(string slug) => TitleKeyPrefix + slug;
    public static string UnitKey(string slug) => UnitKeyPrefix + slug;

    /// <summary>Kayıtlı <c>business_type</c> değerinin çeviri anahtarındaki adı. Bilinmeyen / boş değer "hotel" (oda).</summary>
    public static string Slug(string? businessType) => BusinessTypes.Find(businessType)?.Value switch
    {
        BusinessTypes.BoutiqueHotel => "boutique_hotel",
        BusinessTypes.Resort => "resort",
        BusinessTypes.Bungalow => "bungalow",
        BusinessTypes.Villa => "villa",
        BusinessTypes.Apart => "apart",
        BusinessTypes.Pension => "pension",
        BusinessTypes.Hostel => "hostel",
        BusinessTypes.Camping => "camping",
        BusinessTypes.Other => "other",
        _ => "hotel"
    };

    /// <summary>Bütün türlerin anahtar adları, <see cref="BusinessTypes.All"/> sırasıyla.</summary>
    public static IReadOnlyList<string> Slugs { get; } = BusinessTypes.All.Select(o => Slug(o.Value)).ToList();

    public sealed record Pair(string Title, string Unit);

    private static readonly Pair TrRoom = new("Odalarımız", "oda");
    private static readonly Pair EnRoom = new("Our Rooms", "room");
    private static readonly Pair ArRoom = new("غرفنا", "غرفة");

    /// <summary>Seed metinleri (tr / en / ar): dil → tür → başlık + birim. Seed ve eksik çeviri yedeği aynı tablodan.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, Pair>> Defaults { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, Pair>>
        {
            ["tr"] = Table(TrRoom, new("Bungalovlarımız", "bungalov"), new("Villalarımız", "villa"),
                new("Dairelerimiz", "daire"), new("Konaklama seçeneklerimiz", "birim")),
            ["en"] = Table(EnRoom, new("Our Bungalows", "bungalow"), new("Our Villas", "villa"),
                new("Our Apartments", "apartment"), new("Our Accommodation Options", "unit")),
            ["ar"] = Table(ArRoom, new("البنغالوهات لدينا", "بنغالو"), new("فللنا", "فيلا"),
                new("شققنا", "شقة"), new("خيارات الإقامة لدينا", "وحدة")),
        };

    private static IReadOnlyDictionary<string, Pair> Table(Pair room, Pair bungalow, Pair villa, Pair apart, Pair camping) =>
        Slugs.ToDictionary(s => s, s => s switch
        {
            "bungalow" => bungalow,
            "villa" => villa,
            "apart" => apart,
            "camping" => camping,
            _ => room
        });

    /// <summary>
    /// Türe göre değişen genel anahtarların seed metinleri (LanguageSeedData ile birebir; test: LodgingUnitTextTests).
    /// Otelin çeviri ekranında bu metinden farklı bir değer girmesi "kendi metni" sayılır ve tür metninin önüne geçer.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> GenericDefaults { get; } =
        new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["nav.rooms"] = Tri("Odalarımız", "Our Rooms", "غرفنا"),
            ["rooms.title"] = Tri("Odalarımız", "Our Rooms", "غرفنا"),
            ["home.rooms.title"] = Tri("Odalarımız", "Our Rooms", "غرفنا"),
            ["wizard.step_rooms"] = Tri("Oda Seçimi", "Room Selection", "اختيار الغرفة"),
            ["wizard.result_count"] = Tri("{0} oda", "{0} room(s)", "{0} غرفة"),
            ["wizard.rooms_count"] = Tri("{0} oda", "{0} rooms", "{0} غرف"),
            ["wizard.rooms"] = Tri("Odalar", "Rooms", "الغرف"),
            ["wizard.select_room"] = Tri("Odayı seç", "Select room", "اختر الغرفة"),
            ["wizard.select_this_room"] = Tri("Bu odayı seç", "Select this room", "اختر هذه الغرفة"),
            ["payment.summary_rooms"] = Tri("{0} oda", "{0} rooms", "{0} غرف"),
        };

    private static IReadOnlyDictionary<string, string> Tri(string tr, string en, string ar) =>
        new Dictionary<string, string> { ["tr"] = tr, ["en"] = en, ["ar"] = ar };

    /// <summary>Genel anahtar otelce değiştirilmiş mi: seed metni bilinen dilde ve değer ondan farklı (boş değer değiştirilmemiş sayılır).</summary>
    public static bool IsCustomized(string genericKey, string lang, string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && GenericDefaults.TryGetValue(genericKey, out var byLang)
        && byLang.TryGetValue(lang, out var seed)
        && !string.Equals(value.Trim(), seed, StringComparison.Ordinal);

    /// <summary>
    /// İsteğin etiketleri. <paramref name="translations"/> o dilin çeviri sözlüğüdür (tenant satırları); null ya da eksik
    /// anahtar seed tablosuna düşer. Seed tablosunda olmayan dilde tür anahtarı yoksa genel anahtar kullanılır.
    /// </summary>
    public static LodgingLabels Resolve(string? businessType, string? lang, IReadOnlyDictionary<string, string>? translations)
    {
        lang = string.IsNullOrWhiteSpace(lang) ? "tr" : lang.Trim().ToLowerInvariant();
        var slug = Slug(businessType);
        string? Read(string key) => translations != null && translations.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        Defaults.TryGetValue(lang, out var table);
        var seedPair = table?[slug];
        var typedTitle = Read(TitleKey(slug)) ?? seedPair?.Title;
        var unit = Read(UnitKey(slug)) ?? seedPair?.Unit;
        var roomUnit = table?["hotel"].Unit;
        var isRoomUnit = unit == null || roomUnit == null || string.Equals(unit, roomUnit, StringComparison.OrdinalIgnoreCase);

        var labels = new Dictionary<string, string>(StringComparer.Ordinal);

        // Başlıklar: genel anahtar otelce değiştirilmişse o, yoksa türün başlığı (bilinmeyen dilde tür anahtarı yoksa dokunulmaz).
        foreach (var key in new[] { "nav.rooms", "rooms.title", "home.rooms.title" })
        {
            var current = Read(key);
            if (IsCustomized(key, lang, current) || typedTitle == null) continue;
            labels[key] = typedTitle;
        }

        // Birimi "oda" olmayan türlerde sihirbaz sayaçları ve seçim düğmeleri birim adıyla (yalnız seed dillerinde).
        string? resultCountOne = null;
        if (!isRoomUnit && unit != null && table != null)
        {
            foreach (var (key, text) in Derived(lang, unit))
                if (!IsCustomized(key, lang, Read(key))) labels[key] = text;
            if (labels.ContainsKey("wizard.result_count"))
                resultCountOne = "{0} " + unit;
        }

        return new LodgingLabels(slug, lang, typedTitle ?? Read("rooms.title") ?? TrRoom.Title, unit ?? TrRoom.Unit, isRoomUnit,
            labels, resultCountOne);
    }

    private static IEnumerable<(string Key, string Text)> Derived(string lang, string unit)
    {
        switch (lang)
        {
            case "tr":
            {
                var tr = CultureInfo.GetCultureInfo("tr-TR");
                yield return ("wizard.step_rooms", Capitalize(unit, tr) + " Seçimi");
                yield return ("wizard.result_count", "{0} " + unit);
                yield return ("wizard.rooms_count", "{0} " + unit);
                yield return ("payment.summary_rooms", "{0} " + unit);
                yield return ("wizard.rooms", Capitalize(TurkishPlural(unit), tr));
                yield return ("wizard.select_room", Capitalize(TurkishAccusative(unit), tr) + " seç");
                yield return ("wizard.select_this_room", "Bu " + TurkishAccusative(unit) + " seç");
                break;
            }
            case "en":
            {
                var plural = EnglishPlural(unit);
                yield return ("wizard.step_rooms", Capitalize(unit, CultureInfo.InvariantCulture) + " Selection");
                yield return ("wizard.result_count", "{0} " + plural);
                yield return ("wizard.rooms_count", "{0} " + plural);
                yield return ("payment.summary_rooms", "{0} " + plural);
                yield return ("wizard.rooms", Capitalize(plural, CultureInfo.InvariantCulture));
                yield return ("wizard.select_room", "Select " + unit);
                yield return ("wizard.select_this_room", "Select this " + unit);
                break;
            }
            case "ar":
            {
                var plural = ArabicPlurals.GetValueOrDefault(unit, unit);
                yield return ("wizard.step_rooms", "اختيار " + ArabicDefinite(unit));
                yield return ("wizard.result_count", "{0} " + unit);
                yield return ("wizard.rooms_count", "{0} " + plural);
                yield return ("payment.summary_rooms", "{0} " + plural);
                yield return ("wizard.rooms", ArabicDefinite(plural));
                yield return ("wizard.select_room", "اختر " + ArabicDefinite(unit));
                yield return ("wizard.select_this_room", "اختر " + ArabicDefinite(unit));
                break;
            }
        }
    }

    // ---- dil kuralları (yalnız birim adından türetilen kısa etiketler için) ----

    private static string Capitalize(string word, CultureInfo culture) =>
        string.IsNullOrEmpty(word) ? word : char.ToUpper(word[0], culture) + word[1..];

    private const string TurkishVowels = "aıoueiöüâîû";

    private static char? LastTurkishVowel(string word)
    {
        var lower = word.ToLower(CultureInfo.GetCultureInfo("tr-TR"));
        for (var i = lower.Length - 1; i >= 0; i--)
            if (TurkishVowels.Contains(lower[i])) return lower[i];
        return null;
    }

    /// <summary>Çoğul eki büyük ünlü uyumuyla: bungalov → bungalovlar, daire → daireler.</summary>
    public static string TurkishPlural(string word) =>
        word + (LastTurkishVowel(word) is 'a' or 'ı' or 'o' or 'u' or 'â' or 'û' ? "lar" : "ler");

    /// <summary>Belirtme (-i) hâli küçük ünlü uyumuyla, ünlüyle bitende "y" kaynaştırmasıyla: villa → villayı, birim → birimi.
    /// Ünsüz yumuşaması yapılmaz (seed birimlerinde gerekmiyor).</summary>
    public static string TurkishAccusative(string word)
    {
        var suffix = LastTurkishVowel(word) switch
        {
            'a' or 'ı' or 'â' => "ı",
            'o' or 'u' or 'û' => "u",
            'ö' or 'ü' => "ü",
            _ => "i"
        };
        var endsWithVowel = word.Length > 0 && TurkishVowels.Contains(char.ToLower(word[^1], CultureInfo.GetCultureInfo("tr-TR")));
        return word + (endsWithVowel ? "y" : "") + suffix;
    }

    /// <summary>İngilizce düzenli çoğul: bungalow → bungalows, unit → units.</summary>
    public static string EnglishPlural(string word)
    {
        if (word.EndsWith("s", StringComparison.OrdinalIgnoreCase) || word.EndsWith("x", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("z", StringComparison.OrdinalIgnoreCase) || word.EndsWith("ch", StringComparison.OrdinalIgnoreCase)
            || word.EndsWith("sh", StringComparison.OrdinalIgnoreCase))
            return word + "es";
        if (word.Length > 1 && word.EndsWith("y", StringComparison.OrdinalIgnoreCase) && !"aeiou".Contains(char.ToLowerInvariant(word[^2])))
            return word[..^1] + "ies";
        return word + "s";
    }

    // Arapça çoğul kurala bağlı değil: seed birimlerinin çoğulları; otelin yazdığı başka birimde tekil kalır.
    private static readonly IReadOnlyDictionary<string, string> ArabicPlurals = new Dictionary<string, string>
    {
        ["غرفة"] = "غرف",
        ["بنغالو"] = "بنغالوهات",
        ["فيلا"] = "فلل",
        ["شقة"] = "شقق",
        ["وحدة"] = "وحدات",
    };

    private static string ArabicDefinite(string word) => word.StartsWith("ال", StringComparison.Ordinal) ? word : "ال" + word;
}

/// <summary>
/// Bir isteğin katalog başlığı ve birim adı (<see cref="LodgingUnitText.Resolve"/>). <see cref="Label"/> genel anahtarın
/// yerine geçen metni verir; türe göre değişmeyen ya da otelin kendi yazdığı anahtarda verilen yedek metin döner.
/// </summary>
public sealed class LodgingLabels(string slug, string lang, string title, string unit, bool isRoomUnit,
    IReadOnlyDictionary<string, string> labels, string? resultCountOne)
{
    /// <summary>Tür anahtarı adı (<c>bungalow</c>, <c>hotel</c> …).</summary>
    public string Slug { get; } = slug;
    public string Lang { get; } = lang;
    /// <summary>Türün katalog başlığı ("Bungalovlarımız"); otelin genel başlığı ayrı (<see cref="Label"/>).</summary>
    public string Title { get; } = title;
    /// <summary>Türün birim adı ("bungalov").</summary>
    public string Unit { get; } = unit;
    /// <summary>Birim "oda" ise sihirbaz metinleri olduğu gibi kalır.</summary>
    public bool IsRoomUnit { get; } = isRoomUnit;
    /// <summary>Tekil sayaç ("1 bungalow"); yalnız sayaç türetildiyse dolu.</summary>
    public string? ResultCountOne { get; } = resultCountOne;
    public IReadOnlyDictionary<string, string> Labels { get; } = labels;

    public string Label(string genericKey, string fallback) =>
        Labels.TryGetValue(genericKey, out var text) ? text : fallback;
}
