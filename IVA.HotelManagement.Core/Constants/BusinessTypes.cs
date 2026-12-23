namespace IVA.HotelManagement.Core.Constants;

/// <summary>
/// İşletme türlerinin tek listesi. İlk kurulum sihirbazı, Site Ayarları ve misafir sitesinin yapısal verisi (JSON-LD)
/// aynı listeyi kullanır. Kayıtlı değer <see cref="SettingKey"/> anahtarında durur; schema.org türü bu değerden
/// türetilir ve uyumluluk için <see cref="SchemaSettingKey"/> anahtarına da yazılır.
/// Bugüne kadar kaydedilmiş bütün değerler (Hotel, LodgingBusiness, Resort, Villa, Bungalow, Apart) listede birebir
/// bulunur; bu yüzden mevcut otellerin verisi taşınmaz.
/// </summary>
public static class BusinessTypes
{
    public const string SettingKey = "business_type";
    public const string SchemaSettingKey = "business_schema_type";

    public const string Hotel = "Hotel";
    public const string BoutiqueHotel = "BoutiqueHotel";
    public const string Resort = "Resort";
    public const string Bungalow = "Bungalow";
    public const string Villa = "Villa";
    public const string Apart = "Apart";
    public const string Pension = "Pension";
    public const string Hostel = "Hostel";
    public const string Camping = "Camping";
    public const string Other = "LodgingBusiness";

    public const string Default = Hotel;
    public const string DefaultSchemaType = "Hotel";

    public sealed record Option(string Value, string Label, string SchemaType);

    /// <summary>Ekrandaki sırayla.</summary>
    public static readonly IReadOnlyList<Option> All =
    [
        new(Hotel, "Otel", "Hotel"),
        new(BoutiqueHotel, "Butik otel", "Hotel"),
        new(Resort, "Tatil köyü / tatil tesisi", "Resort"),
        new(Bungalow, "Bungalov", "LodgingBusiness"),
        new(Villa, "Villa", "LodgingBusiness"),
        new(Apart, "Apart otel", "LodgingBusiness"),
        new(Pension, "Pansiyon", "BedAndBreakfast"),
        new(Hostel, "Hostel", "Hostel"),
        new(Camping, "Kamp alanı", "Campground"),
        new(Other, "Diğer konaklama tesisi", "LodgingBusiness")
    ];

    /// <summary>Kayıtlı değere karşılık gelen tür; büyük/küçük harf duyarsız. Listede yoksa null.</summary>
    public static Option? Find(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return All.FirstOrDefault(o => o.Value.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Misafir sitesinin JSON-LD <c>@type</c> değeri. Tür listedeyse onun karşılığı; değilse eski kayıtlı schema türü
    /// (yalnız harflerden oluşuyorsa), o da yoksa <see cref="DefaultSchemaType"/>.
    /// </summary>
    public static string SchemaTypeFor(string? businessType, string? storedSchemaType)
    {
        var option = Find(businessType);
        if (option != null) return option.SchemaType;

        var stored = storedSchemaType?.Trim();
        return !string.IsNullOrEmpty(stored) && stored.Length <= 60 && stored.All(char.IsAsciiLetter)
            ? stored
            : DefaultSchemaType;
    }

    /// <summary>
    /// Formdan gelen değeri kaydedilecek değere çevirir. Listedeki değer kanonik yazımıyla döner; boş değer varsayılandır.
    /// Listede olmayan bir değer yalnız hâlihazırda kayıtlı değerle aynıysa korunur (eski serbest değerler sessizce
    /// "Otel"e dönmesin diye). Bunun dışındaki değerler geçersizdir: null döner.
    /// </summary>
    public static string? Normalize(string? submitted, string? current)
    {
        if (string.IsNullOrWhiteSpace(submitted)) return Default;
        var option = Find(submitted);
        if (option != null) return option.Value;

        var trimmed = submitted.Trim();
        return current != null && trimmed.Equals(current.Trim(), StringComparison.Ordinal) ? trimmed : null;
    }
}
