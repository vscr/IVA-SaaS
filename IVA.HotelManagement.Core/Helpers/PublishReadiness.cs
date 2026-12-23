namespace IVA.HotelManagement.Core.Helpers;

public enum ReadinessLevel
{
    /// <summary>Yayın için gerekli: eksikken "Siteyi yayınla" kapalıdır.</summary>
    Required = 1,
    /// <summary>Önerilen: yayını engellemez, uyarı olarak gösterilir.</summary>
    Recommended = 2,
    /// <summary>Sonra panelde tamamlanabilir: bilgi.</summary>
    Later = 3
}

public sealed record ReadinessItem(string Key, ReadinessLevel Level, bool Ok, string Label, string? Detail, string? Link);

/// <summary>Yayın kontrol listesinin girdisi: veritabanı ve ayarlardan derlenen sayılar (Web katmanı doldurur).</summary>
public sealed record PublishReadinessSnapshot
{
    public bool SetupCompleted { get; init; }
    public string? BusinessName { get; init; }
    public bool BusinessTypeValid { get; init; }
    public bool HasContact { get; init; }
    public bool HasAddress { get; init; }
    public int RoomTypesWithActiveRooms { get; init; }
    public int ActiveRooms { get; init; }
    public int ActiveRoomsWithoutPrice { get; init; }
    public bool RulesConfirmed { get; init; }
    public IReadOnlyList<string> OfflinePaymentMethods { get; init; } = [];
    public bool OnlinePaymentReady { get; init; }
    public IReadOnlyList<string> LanguagesMissingTypeNames { get; init; } = [];
    public bool HasCompanyTitle { get; init; }
    public bool HasHeroImage { get; init; }
    public bool HasLogo { get; init; }
    public int ActiveRoomsWithoutPhoto { get; init; }
    public bool HasMersis { get; init; }
    public bool HasKep { get; init; }
    public bool MailReady { get; init; }
    public bool HasRoomFeatures { get; init; }
    public bool IsPremium { get; init; }
    public bool OnlinePaymentGranted { get; init; }
    public bool ChannexGranted { get; init; }
    public bool PassportOcrGranted { get; init; }
}

public sealed record PublishReadinessResult(IReadOnlyList<ReadinessItem> Items)
{
    public IReadOnlyList<ReadinessItem> Required => Items.Where(i => i.Level == ReadinessLevel.Required).ToList();
    public IReadOnlyList<ReadinessItem> Recommended => Items.Where(i => i.Level == ReadinessLevel.Recommended).ToList();
    public IReadOnlyList<ReadinessItem> Later => Items.Where(i => i.Level == ReadinessLevel.Later).ToList();
    public IReadOnlyList<ReadinessItem> MissingRequired => Required.Where(i => !i.Ok).ToList();
    public bool CanPublish => MissingRequired.Count == 0;
}

/// <summary>
/// Misafir sitesinin yayına alınabilmesi için kontrol listesi (SETUP_WIZARD_REDESIGN.md, 3. ve 9. bölüm).
/// Saf hesap: sihirbazın özet adımı ve paneldeki kontrol listesi aynı sonucu gösterir. Kurulum sürerken eksik madde
/// sihirbaz adımına, kurulum bittiyse panel ekranına bağlanır.
/// </summary>
public static class PublishReadiness
{
    public static PublishReadinessResult Evaluate(PublishReadinessSnapshot s)
    {
        string Link(int step, string panel) => s.SetupCompleted ? panel : $"/Setup/Step/{step}";
        var items = new List<ReadinessItem>();
        void Add(string key, ReadinessLevel level, bool ok, string label, string? detail, string? link) =>
            items.Add(new ReadinessItem(key, level, ok, label, detail, link));

        // Yayın için gerekli
        var businessOk = !string.IsNullOrWhiteSpace(s.BusinessName) && s.BusinessTypeValid && s.HasContact && s.HasAddress;
        Add("business", ReadinessLevel.Required, businessOk, "İşletme bilgileri",
            businessOk ? null : "İşletme adı, türü, telefon ya da e-posta ve adres girilmeli.",
            Link(1, "/Admin/Branding#businessIdentity"));
        Add("rooms", ReadinessLevel.Required, s.RoomTypesWithActiveRooms > 0,
            s.RoomTypesWithActiveRooms > 0 ? $"{s.RoomTypesWithActiveRooms} oda tipi, {s.ActiveRooms} oda" : "Oda tipi ve oda",
            s.RoomTypesWithActiveRooms > 0 ? null : "En az bir oda tipi ve o tipte en az bir aktif oda gerekli.",
            Link(2, "/Admin/RoomType"));
        var pricesOk = s.ActiveRooms > 0 && s.ActiveRoomsWithoutPrice == 0;
        Add("prices", ReadinessLevel.Required, pricesOk, "Fiyatlar",
            pricesOk ? null : s.ActiveRooms == 0 ? "Önce oda açılmalı." : $"{s.ActiveRoomsWithoutPrice} odanın gecelik fiyatı yok.",
            Link(3, "/Admin/RoomManagement"));
        Add("rules", ReadinessLevel.Required, s.RulesConfirmed, "Kurallar, vergi, iptal ve ön ödeme",
            s.RulesConfirmed ? null : "Giriş/çıkış saati, vergi oranları ve iptal koşulları onaylanmalı.",
            Link(4, "/Admin/StayRules"));
        var paymentOk = s.OfflinePaymentMethods.Count > 0 || s.OnlinePaymentReady;
        Add("payment", ReadinessLevel.Required, paymentOk, "Misafir ödeme yolu",
            paymentOk ? null : "Misafir ödeme yolu yok: site rezervasyon alamaz.",
            Link(5, "/Admin/PaymentMethods"));
        var languagesOk = s.LanguagesMissingTypeNames.Count == 0;
        Add("languages", ReadinessLevel.Required, languagesOk, "Açık dillerde oda tipi adları",
            languagesOk ? null : $"Eksik dil: {string.Join(", ", s.LanguagesMissingTypeNames)}. Çevirin ya da dili kapatın.",
            Link(6, "/Admin/RoomType"));
        Add("legal", ReadinessLevel.Required, s.HasCompanyTitle, "Ticari ünvan",
            s.HasCompanyTitle ? null : "Mesafeli satış ve KVKK metinleri için ticari ünvan gerekli.",
            Link(8, "/Admin/CompanyTax"));

        // Önerilen
        Add("hero", ReadinessLevel.Recommended, s.HasHeroImage, "Kapak görseli", s.HasHeroImage ? null : "Ana sayfada kapak görseli yok.",
            Link(7, "/Admin/Branding"));
        Add("room-photos", ReadinessLevel.Recommended, s.ActiveRoomsWithoutPhoto == 0 && s.ActiveRooms > 0, "Oda fotoğrafları",
            s.ActiveRoomsWithoutPhoto == 0 ? null : $"{s.ActiveRoomsWithoutPhoto} odanın fotoğrafı yok.",
            Link(7, "/Admin/RoomManagement"));
        Add("logo", ReadinessLevel.Recommended, s.HasLogo, "Logo", s.HasLogo ? null : "Logo yüklenmedi.",
            Link(7, "/Admin/Branding"));
        Add("legal-ids", ReadinessLevel.Recommended, s.HasMersis && s.HasKep, "MERSİS ve KEP",
            s.HasMersis && s.HasKep ? null : !s.HasMersis && !s.HasKep ? "MERSİS no ve KEP adresi boş." : !s.HasMersis ? "MERSİS no boş." : "KEP adresi boş.",
            Link(8, "/Admin/CompanyTax"));
        Add("mail", ReadinessLevel.Recommended, s.MailReady, "E-posta gönderimi",
            s.MailReady ? null : "Kapalı: misafire onay e-postası gitmez. E-posta ayarı yapılınca açılır; yetkiniz yoksa platform yöneticinizle görüşün.",
            "/Admin/EmailNotifications");
        Add("features", ReadinessLevel.Recommended, s.HasRoomFeatures, "Oda özellikleri",
            s.HasRoomFeatures ? null : "Odalara özellik (klima, Wi-Fi …) atanmadı.", "/Admin/FeatureCatalog");

        // Sonra panelde
        Add("extras", ReadinessLevel.Later, true, "Ek hizmetler", null, "/Admin/ExtraService");
        Add("staff", ReadinessLevel.Later, true, "Personel hesapları ve rolleri", null, "/Admin/Personnel");
        Add("ical", ReadinessLevel.Later, true, "iCal senkronizasyonu", null, "/Admin/Calendar/IcalSettings");
        Add("agency", ReadinessLevel.Later, true, "Acenteler", null, "/Admin/Agency");
        Add("lookups", ReadinessLevel.Later, true, "Tanım listeleri", null, "/Admin/Lookup");
        Add("rates", ReadinessLevel.Later, true, "Döviz gösterimi", null, "/Admin/PaymentMethods#exchangeDisplay");
        Add("identity", ReadinessLevel.Later, true, "Rezervasyon no öneki", null, "/Admin/StayRules");
        Add("social", ReadinessLevel.Later, true, "Sosyal bağlantılar", null, "/Admin/Contact");
        Add("seo", ReadinessLevel.Later, true, "Arama ve Google (SEO, Google Analytics)", null, "/Admin/Seo");
        Add("pages", ReadinessLevel.Later, true, "Sayfa içerikleri", null, "/Admin/PageManagement");
        Add("translations", ReadinessLevel.Later, true, "Site çevirileri", null, "/Admin/Translation");
        Add("kbs", ReadinessLevel.Later, true, "KBS (Jandarma bildirimi)", null, "/Admin/Integrations");

        // Premium özellikler (paket durumuna göre)
        Add("premium-channex", ReadinessLevel.Later, s.ChannexGranted, "Channex kanal yöneticisi",
            PremiumDetail(s, s.ChannexGranted, "Kanal Yönetimi ekranından bağlanır."), s.ChannexGranted ? "/admin/ChannelManager" : null);
        Add("premium-online-payment", ReadinessLevel.Later, s.OnlinePaymentGranted, "Kartla online ödeme",
            PremiumDetail(s, s.OnlinePaymentGranted, s.OnlinePaymentReady ? "Açık ve hazır." : "Sağlayıcı bilgilerini Finans → Ödeme Yöntemleri'nden girin."),
            s.OnlinePaymentGranted ? "/Admin/PaymentMethods" : null);
        Add("premium-ocr", ReadinessLevel.Later, s.PassportOcrGranted, "Pasaport/kimlik okuma (OCR)",
            PremiumDetail(s, s.PassportOcrGranted, "Açık."), null);

        return new PublishReadinessResult(items);
    }

    /// <summary>Premium özelliğin pakete göre durumu (SETUP_WIZARD_REDESIGN.md, 5. bölüm).</summary>
    public static string PremiumDetail(PublishReadinessSnapshot s, bool granted, string grantedText) =>
        granted ? grantedText
        : s.IsPremium ? "Paketinizde seçili değil. Açmak için platform yöneticinizle görüşün."
        : "Premium pakette. Paket değişikliği için platform yöneticinizle görüşün.";
}
