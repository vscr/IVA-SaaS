namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// Kanal kodu → otel sahibine gösterilen site adı (Kanal Yönetimi, 22.11.2026). Kaynaklar: rezervasyon revizyonundaki
/// <c>OtaChannel</c> (IVA'nın normalize ettiği kod: booking, airbnb, hotels, crs-offline), Channex kanal bağlantısının
/// adaptör kodu (BookingCom, AirBNB, Expedia…) ve Channex'in üç harfli rezervasyon kanalı kodları (BDC, ABB, EXP…).
/// Karşılaştırma büyük/küçük harf, boşluk, <c>_</c>, <c>.</c> ve <c>-</c> farklarını yok sayar.
/// Ham kod sahibe hiçbir zaman basılmaz: bilinmeyen bir kod tek bir genel adla ("Diğer site") temsil edilir.
/// </summary>
public static class ChannelSiteNames
{
    /// <summary>Channex'te etkin ama adı tanınmayan kanal(lar).</summary>
    public const string OtherSite = "Diğer site";
    /// <summary>Son rezervasyonlarda Channex CRS / test / kaynağı boş rezervasyon.</summary>
    public const string ChannelManager = "Kanal yöneticisi";
    /// <summary>Son rezervasyonlarda adı tanınmayan site.</summary>
    public const string UnknownSite = "Rezervasyon sitesi";

    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal)
    {
        ["booking"] = "Booking.com", ["bookingcom"] = "Booking.com", ["bdc"] = "Booking.com",
        ["airbnb"] = "Airbnb", ["abb"] = "Airbnb",
        // "hotels": IVA'nın Expedia ve Hotels.com rezervasyonları için tek iç kodu; ikisi de Expedia bağlantısından gelir.
        ["expedia"] = "Expedia", ["exp"] = "Expedia", ["hotels"] = "Expedia", ["hotelscom"] = "Expedia",
        ["agoda"] = "Agoda", ["ago"] = "Agoda",
        ["vrbo"] = "Vrbo", ["vrb"] = "Vrbo", ["homeaway"] = "Vrbo",
        ["google"] = "Google", ["googlehotels"] = "Google", ["googlehotel"] = "Google", ["googlehotelari"] = "Google",
        ["tripcom"] = "Trip.com", ["trip"] = "Trip.com", ["ctrip"] = "Trip.com", ["ctp"] = "Trip.com",
        ["hostelworld"] = "Hostelworld",
        ["hotelbeds"] = "Hotelbeds", ["hbd"] = "Hotelbeds",
        ["tripadvisor"] = "Tripadvisor",
        ["traveloka"] = "Traveloka", ["trk"] = "Traveloka",
        ["otelz"] = "Otelz", ["otelzcom"] = "Otelz",
        ["etstur"] = "Etstur", ["tatilbudur"] = "Tatilbudur", ["jollytur"] = "Jolly Tur", ["odamax"] = "Odamax"
    };

    // Channex CRS uygulaması, staging test kanalı, Channex'in kendisi ve iç teknik kanal: sahip için "site" değildir.
    private static readonly HashSet<string> Internal = new(StringComparer.Ordinal)
    {
        "", "crs", "crsoffline", "offline", "channex", "channexcrs", "bookingcrs", "gbg", "garbage", "test", "other"
    };

    private static string Key(string? code) =>
        new((code ?? "").Trim().ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());

    /// <summary>Bilinen site adı; bilinmeyen, CRS/test ya da boş kod için null.</summary>
    public static string? KnownSite(string? code) => Known.GetValueOrDefault(Key(code));

    /// <summary>CRS/test/Channex/boş: sahibe site olarak gösterilmez.</summary>
    public static bool IsInternal(string? code) => Internal.Contains(Key(code));

    /// <summary>Channex'te etkin kanal: bilinen ad, iç kanal için null, bilinmeyen için <see cref="OtherSite"/>.</summary>
    public static string? ConnectedSite(string? code) =>
        KnownSite(code) ?? (IsInternal(code) ? null : OtherSite);

    /// <summary>Son rezervasyon satırındaki kanal adı.</summary>
    public static string Booking(string? code) =>
        KnownSite(code) ?? (IsInternal(code) ? ChannelManager : UnknownSite);

    /// <summary>Tekil, sıralı liste; <see cref="OtherSite"/> en sonda.</summary>
    public static List<string> Order(IEnumerable<string?> sites) => sites.OfType<string>()
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(s => s == OtherSite).ThenBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
}
