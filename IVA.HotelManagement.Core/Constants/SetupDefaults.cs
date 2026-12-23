using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Core.Constants;

/// <summary>
/// İlk kurulum sihirbazının işletme türüne göre önerdiği Türkçe oda tipi adı ve oda kodu biçimi.
/// Otel türlerinde kodlar 101'den, bungalov/villa/apartta harf önekiyle 1'den, diğerlerinde 1'den başlar.
/// </summary>
public static class SetupDefaults
{
    public sealed record RoomNaming(string TypeName, string CodePrefix, int FirstNumber);

    public static RoomNaming ForBusinessType(string? businessType) => BusinessTypes.Find(businessType)?.Value switch
    {
        BusinessTypes.Hotel or BusinessTypes.BoutiqueHotel or BusinessTypes.Resort => new("Standart Oda", "", 101),
        BusinessTypes.Bungalow => new("Bungalov", "B", 1),
        BusinessTypes.Villa => new("Villa", "V", 1),
        BusinessTypes.Apart => new("Apart Daire", "A", 1),
        BusinessTypes.Hostel => new("Yatakhane", "", 1),
        BusinessTypes.Camping => new("Çadır Alanı", "", 1),
        _ => new("Oda", "", 1)
    };

    /// <summary>
    /// <paramref name="count"/> adet kullanılmamış oda kodu üretir: önek + sıra numarası. Kullanılmış kod atlanır.
    /// Önek kurallara uymuyorsa (ya da 10 karaktere sığmıyorsa) önek kullanılmaz.
    /// </summary>
    public static List<string> GenerateCodes(string? prefix, int firstNumber, int count, IEnumerable<string> usedCodes)
    {
        var used = new HashSet<string>(usedCodes, StringComparer.OrdinalIgnoreCase);
        var cleanPrefix = (prefix ?? "").Trim();
        if (cleanPrefix.Length > 0 && RoomCodeRules.Validate(cleanPrefix + "1") != null) cleanPrefix = "";

        var codes = new List<string>();
        var number = Math.Max(firstNumber, 0);
        while (codes.Count < count && number < 1_000_000)
        {
            var code = cleanPrefix + number;
            number++;
            if (code.Length > RoomCodeRules.MaxLength) break;
            if (used.Add(code)) codes.Add(code);
        }
        return codes;
    }

    /// <summary>Oda adı önerisi: "{Tip adı} {sıra}", ör. "Bungalov 1".</summary>
    public static string RoomName(string typeName, int ordinal) => $"{typeName.Trim()} {ordinal}";

    /// <summary>Sihirbazda bir oda tipinden tek seferde açılabilecek en fazla oda.</summary>
    public const int MaxRoomsPerType = 50;

    /// <summary>Sihirbazda en fazla oda tipi.</summary>
    public const int MaxRoomTypes = 10;

    // ---------------------------------------------------------------- "her birim ayrı" (birim başına bir oda tipi)

    /// <summary>"Her birim ayrı" girişinde en fazla birim (her birim bir oda tipi ve bir oda açar).</summary>
    public const int MaxUnits = 20;

    /// <summary>
    /// Bu işletme türlerinde odalar genelde birbirinden farklıdır (her bungalovun kendi fiyatı): sihirbazın oda adımı
    /// "her birim ayrı" seçili açılır. Diğer türlerde oda tipi girişi seçili gelir.
    /// </summary>
    public static bool PrefersUnits(string? businessType) => BusinessTypes.Find(businessType)?.Value is
        BusinessTypes.Bungalow or BusinessTypes.Villa or BusinessTypes.Apart or BusinessTypes.BoutiqueHotel;

    /// <summary>Birim adı önerisinin ilk kelimesi: Bungalov, Villa, Daire; diğer türlerde Oda.</summary>
    public static string UnitWord(string? businessType) => BusinessTypes.Find(businessType)?.Value switch
    {
        BusinessTypes.Bungalow => "Bungalov",
        BusinessTypes.Villa => "Villa",
        BusinessTypes.Apart => "Daire",
        _ => "Oda"
    };

    /// <summary>
    /// Sıradaki birim adı: listede "{kelime} {n}" biçimindeki en büyük n'nin bir fazlası (ör. "Bungalov 3" varsa
    /// "Bungalov 4"); listede kullanılmış bir ad hiç önerilmez.
    /// </summary>
    public static string NextUnitName(string? businessType, IEnumerable<string?> names)
    {
        var word = UnitWord(businessType);
        var taken = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToList();
        var max = 0;
        foreach (var name in taken)
            if (name.StartsWith(word + " ", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(name[(word.Length + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
                max = Math.Max(max, n);
        var next = Math.Max(max, 0) + 1;
        while (taken.Contains(RoomName(word, next), StringComparer.OrdinalIgnoreCase)) next++;
        return RoomName(word, next);
    }
}
