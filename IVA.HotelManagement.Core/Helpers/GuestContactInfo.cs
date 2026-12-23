namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafir sitesinin İletişim ve Hakkımızda sayfalarının ortak verisi (docs/GUEST_CONTACT_ABOUT.md). Yalnız panelde girilmiş
/// bilgi okunur, hiçbir alan uydurulmaz: boş alan <c>null</c> (ya da boş liste) döner ve o blok basılmaz.
/// </summary>
/// <remarks>
/// Yeni anahtarlar (migration yok, SiteSettings anahtar/değer): <c>contact_hours_{dil}</c> (iletişim saatleri, kısa metin),
/// <c>contact_directions_{dil}</c> (nasıl gelinir, çok satırlı) ve <see cref="MapEmbed.DisabledKey"/>. Dil metni yoksa Türkçe
/// metin gösterilir ve görünüm bunu <c>lang</c> özniteliğiyle işaretler (<see cref="LocalizedText.FallbackLanguage"/>).
/// </remarks>
public sealed record GuestContactInfo(
    string? Address,
    string? Phone,
    string? PhoneDial,
    string? Email,
    string? WhatsAppDigits,
    IReadOnlyList<GuestSocialLink> Social,
    LocalizedText? Hours,
    LocalizedText? Directions,
    GuestStayTimes? StayTimes,
    MapEmbed.GuestMap? Map)
{
    public const string HoursKeyPrefix = "contact_hours_";
    public const string DirectionsKeyPrefix = "contact_directions_";
    public const int HoursMaxLength = 200;
    public const int DirectionsMaxLength = 1000;

    /// <summary>Panelde metin girilen diller (rezervasyon notlarıyla aynı üç dil).</summary>
    public static readonly IReadOnlyList<string> PanelLanguages = ["tr", "en", "ar"];

    public static string HoursKey(string lang) => HoursKeyPrefix + lang;
    public static string DirectionsKey(string lang) => DirectionsKeyPrefix + lang;

    /// <summary>"+90 532 …" gibi yazılmış numaranın tel: bağlantısı (boşluk, tire ve parantez atılır).</summary>
    public static string Dial(string phone) =>
        phone.Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "");

    /// <summary>WhatsApp ekranda "+" ve rakamlarla (wa.me bağlantısı yalnız rakam ister).</summary>
    public string? WhatsAppDisplay => WhatsAppDigits == null ? null : "+" + WhatsAppDigits;

    public static GuestContactInfo FromSettings(IReadOnlyDictionary<string, string?> settings, string? lang)
    {
        lang = string.IsNullOrWhiteSpace(lang) ? "tr" : lang.Trim().ToLowerInvariant();
        string? Read(string key) => settings.GetValueOrDefault(key) is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

        var phone = Read("contact_phone");
        var whatsapp = new string((Read("whatsapp_number") ?? "").Where(char.IsAsciiDigit).ToArray());

        var social = new List<GuestSocialLink>();
        foreach (var (key, kind, icon, label) in SocialKeys)
            if (WebLink(Read(key)) is { } url) social.Add(new GuestSocialLink(kind, url, icon, label));

        return new GuestContactInfo(
            Read("contact_address"),
            phone,
            phone == null ? null : Dial(phone),
            Read("contact_email"),
            whatsapp.Length == 0 ? null : whatsapp,
            social,
            Localized(settings, HoursKeyPrefix, lang),
            Localized(settings, DirectionsKeyPrefix, lang),
            GuestStayTimes.FromSettings(settings),
            MapEmbed.ForGuestSite(settings, lang));
    }

    // Sosyal bağlantılar panelde "İletişim ve Sosyal Bağlantılar" ekranında; marka adları dile göre değişmez.
    private static readonly (string Key, string Kind, string Icon, string Label)[] SocialKeys =
    [
        ("instagram_url", "instagram", "bi-instagram", "Instagram"),
        ("facebook_url", "facebook", "bi-facebook", "Facebook"),
        ("youtube_url", "youtube", "bi-youtube", "YouTube"),
        ("google_business_url", "google", "bi-google", "Google")
    ];

    /// <summary>Yalnız http/https mutlak adres bağlantı olur (javascript: vb. basılmaz).</summary>
    public static string? WebLink(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? value!.Trim()
            : null;

    /// <summary>Dilin metni; yoksa Türkçe metin (yedek dil işaretli); o da yoksa <c>null</c>.</summary>
    public static LocalizedText? Localized(IReadOnlyDictionary<string, string?> settings, string keyPrefix, string lang)
    {
        static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Replace("\r\n", "\n").Trim();
        if (Clean(settings.GetValueOrDefault(keyPrefix + lang)) is { } own) return new LocalizedText(own, null);
        if (lang != "tr" && Clean(settings.GetValueOrDefault(keyPrefix + "tr")) is { } tr) return new LocalizedText(tr, "tr");
        return null;
    }
}

public sealed record GuestSocialLink(string Kind, string Url, string Icon, string Label);

/// <summary>Panel metni; <see cref="FallbackLanguage"/> doluysa sayfanın dilinde metin yok, o dildeki metin gösteriliyor.</summary>
public sealed record LocalizedText(string Text, string? FallbackLanguage)
{
    /// <summary>Boş satırlar atılmış satırlar (çok satırlı metin paragraf olarak basılır).</summary>
    public IReadOnlyList<string> Lines =>
        Text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
}

/// <summary>
/// Giriş/çıkış saati yalnız panelde girilmişse (rezervasyon ekranlarının 15:00 / 11:00 varsayılanı tanıtım sayfalarında
/// "bilgi" olarak gösterilmez). Biri girilmişse yalnız o basılır.
/// </summary>
public sealed record GuestStayTimes(string? CheckIn, string? CheckOut)
{
    public static GuestStayTimes? FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var checkIn = StayPolicy.ParseTime(settings.GetValueOrDefault(StayPolicy.CheckInTimeKey));
        var checkOut = StayPolicy.ParseTime(settings.GetValueOrDefault(StayPolicy.CheckOutTimeKey));
        if (checkIn == null && checkOut == null) return null;
        return new GuestStayTimes(
            checkIn is { } i ? StayPolicy.FormatTime(i) : null,
            checkOut is { } o ? StayPolicy.FormatTime(o) : null);
    }
}

/// <summary>
/// Hakkımızda sayfası: otomatik bölümler (rakamlar, olanaklar, galeri, konum) yalnız bu sayfada. Sayfa türü yok; panelde
/// "Hakkımızda" başlığıyla açılan sayfanın adresi <c>hakkimizda</c> olur (PageSlug). Yalnız içerik (Content) türündeki,
/// yasal belge olmayan sayfa sayılır; galeri ve yasal sayfalar etkilenmez.
/// </summary>
public static class AboutPage
{
    public static readonly IReadOnlySet<string> Slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "hakkimizda", "hakkinda", "biz-kimiz", "about", "about-us", "aboutus"
    };

    public static bool Applies(string? slug, IVA.HotelManagement.Core.Enums.PageType type, string? legalDocument) =>
        type == IVA.HotelManagement.Core.Enums.PageType.Content &&
        string.IsNullOrEmpty(legalDocument) &&
        slug != null && Slugs.Contains(slug.Trim());
}
