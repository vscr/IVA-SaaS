namespace IVA.HotelManagement.Web.Infrastructure;

/// <param name="Badge">Bağlantının yanındaki sayaç (ör. onay bekleyen acente talebi); 0 ise gösterilmez.</param>
public sealed record AdminMenuItem(string Key, string Label, string Url, string Icon, int Badge = 0);
public sealed record AdminMenuGroup(string Id, string Label, string Icon, IReadOnlyList<AdminMenuItem> Items);

public static class AdminMenu
{
    /// <summary>
    /// Site Ayarları ekranının bölümleri (menü yeniden gruplaması, 06.11.2026). 07.11.2026'dan beri her bölümün kendi
    /// İngilizce adresi vardır (<c>/Admin/{Path}</c>, ör. <c>/Admin/PaymentMethods</c>); eski <c>/Admin/SiteSettings?tab=…</c>
    /// adresleri kalıcı olarak buraya yönlenir. <see cref="Tab"/> iç anahtardır (formlardaki returnTab değeri, eski sekme adı);
    /// adreste görünmez. Menü anahtarı, ad ve başlık buradan gelir.
    /// </summary>
    public sealed record SettingsSection(string Tab, string Path, string MenuKey, string Label, string Icon, string Subtitle)
    {
        public string Url => "/Admin/" + Path;
    }

    /// <summary>Bölüm adreslerinin rota kalıbı (SiteSettingsController): yalnız bu dokuz yol eşleşir, büyük/küçük harf duyarsız.
    /// Tesis Kimliği (/Admin/PropertyIdentity) 16.11.2026'da kaldırıldı: otel adı, işletme adı ve türü Ana Sayfa ve Marka
    /// ekranındaki "Otel Adı ve Tanıtım" kartındadır; eski adres oraya kalıcı yönlenir (<see cref="LegacyPropertyIdentityUrl"/>).</summary>
    public const string SettingsRoute =
        "/Admin/{section:regex(^(Branding|StayRules|CompanyTax|Contact|PaymentMethods|Integrations|EmailNotifications|Theme|SiteLanguages)$)}";

    /// <summary>Kaldırılan Tesis Kimliği ekranının alanlarının yeni yeri (Ana Sayfa ve Marka → Otel Adı ve Tanıtım kartı).</summary>
    public const string LegacyPropertyIdentityUrl = "/Admin/Branding#businessIdentity";

    public static readonly IReadOnlyList<SettingsSection> SettingsSections =
    [
        new("marka", "Branding", "SiteBrand", "Ana Sayfa ve Marka", "bi-images",
            "Otel adı ve türü, misafir sitesinde görünen logo, sekme ikonu, ana sayfa slaytları, tanıtım videosu, slogan ve alt bilgi."),
        new("kurallar", "StayRules", "StayRules", "Konaklama ve Rezervasyon Kuralları", "bi-clock",
            "Giriş/çıkış saatleri, evcil hayvan ve sigara, çocuk ücretleri, kimlik zorunluluğu, rezervasyon numarası ve misafir notları."),
        new("sirket", "CompanyTax", "CompanyTax", "Şirket ve Vergi", "bi-receipt",
            "Fatura ve yasal metinleri besleyen şirket bilgileri ile misafire gösterilen vergi dökümü."),
        new("iletisim", "Contact", "SiteContact", "İletişim ve Sosyal Bağlantılar", "bi-telephone",
            "Misafirlerin kullandığı adres, telefon, e-posta, WhatsApp, harita ve sosyal medya bağlantıları."),
        new("odeme", "PaymentMethods", "PaymentMethods", "Ödeme Yöntemleri", "bi-credit-card",
            "Kartla online ödeme, havale, otelde ödeme, Western Union ve ödeme bekleme süreleri."),
        new("entegrasyonlar", "Integrations", "Integrations", "Entegrasyonlar ve Paketim", "bi-plug",
            "Paketinizdeki özellikler ve Jandarma KBS bağlantısı."),
        new("eposta", "EmailNotifications", "EmailNotifications", "E-posta ve Bildirimler", "bi-envelope-at",
            "E-posta gönderim hesabı, bağlantı testi ve hangi olaylarda bildirim gideceği."),
        new("tema", "Theme", "Theme", "Tema", "bi-palette",
            "Misafir sitesinin renkleri, yazı tipleri, köşeleri ve açık/koyu modu."),
        new("diller", "SiteLanguages", "SiteLanguages", "Diller ve Çeviriler", "bi-translate",
            "Misafir sitesinin açık dilleri, site metinleri ve oda çevirileri."),
    ];

    /// <summary>Eski sekme bağlantıları (yer imleri, eski e-postalar) yeni bölüme açılır.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacySettingsTabs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["genel"] = "marka",
        ["moduller"] = "entegrasyonlar",
        ["yasal"] = "sirket",
        // Tesis Kimliği ekranı kaldırıldı (16.11.2026); alanları Ana Sayfa ve Marka'da.
        ["kimlik"] = "marka",
        ["PropertyIdentity"] = "marka",
    };

    /// <summary>Sekme adını (yeni, eski ya da bilinmeyen) Site Ayarları bölümüne çevirir; bilinmeyen ad ilk bölümü açar.</summary>
    public static SettingsSection ResolveSettingsSection(string? tab) => FindSettingsSection(tab) ?? SettingsSections[0];

    /// <summary>İç anahtar, eski sekme adı ya da adres parçası (ör. "PaymentMethods") ile bölüm; bilinmeyen ad null.</summary>
    public static SettingsSection? FindSettingsSection(string? name)
    {
        var key = (name ?? "").Trim();
        if (LegacySettingsTabs.TryGetValue(key, out var mapped)) key = mapped;
        return SettingsSections.FirstOrDefault(s => string.Equals(s.Tab, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Path, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Bölümün adresi (ör. <c>/Admin/PaymentMethods</c>); iç anahtar, eski sekme adı ya da adres parçası alır.</summary>
    public static string SettingsUrl(string tab) => ResolveSettingsSection(tab).Url;

    private static AdminMenuItem Section(string tab)
    {
        var s = SettingsSections.Single(x => x.Tab == tab);
        return new AdminMenuItem(s.MenuKey, s.Label, s.Url, s.Icon);
    }

    public static IReadOnlyList<AdminMenuGroup> Build(
        Func<string, bool> can,
        bool isAdmin,
        bool isTenantOwner,
        bool tenantHosting,
        bool icalEnabled,
        bool agencyEnabled,
        bool extraServicesEnabled,
        bool channexEnabled,
        bool isStaff = false,
        int agencyPending = 0)
    {
        var groups = new List<AdminMenuGroup>();

        void Add(string id, string label, string icon, params (bool Visible, AdminMenuItem Item)[] links)
        {
            var visible = links.Where(x => x.Visible).Select(x => x.Item).ToArray();
            if (visible.Length > 0)
                groups.Add(new AdminMenuGroup(id, label, icon, visible));
        }

        // Gruplar (Codex panel menü incelemesi §4, 06.11.2026; 22.11.2026 Fiyatlar ayrıldı): Bugün _AdminLayout'taki bağımsız bağlantıdır, yedi grup
        // aşağıda. Her bağlantı kendi SaaS izin/modül sınırını korur; rotalar değişmedi.
        var settings = can("settings.view");
        Add("FrontDesk", "Rezervasyon ve Ön Büro", "bi-clipboard2-check",
            (can("calendar.view"), new("Calendar", "Doluluk Takvimi", "/Admin/Calendar", "bi-calendar-week")),
            (can("reservations.view"), new("Reservations", "Rezervasyonlar", "/Admin/ReservationManagement", "bi-calendar-check")),
            // Misafir profili (Heritage): Admin/Manager; ön büro (Staff) misafir geçmişini ve notları görmez.
            (!isStaff && can("reservations.view"), new("Guests", "Misafirler", "/Admin/Guest", "bi-people")),
            // Acente A-a: tek "Acenteler" sayfası (onay bölümü + liste + çekmece); yanında onay bekleyen talep sayısı.
            // Görmek reservations.edit ister; ekleme/düzenleme sayfada yalnız Admin'e açılır.
            (agencyEnabled && can("reservations.edit"), new("Agencies", "Acenteler", "/Admin/Agency", "bi-shop", agencyPending)),
            // Günlük KBS (Heritage): konaklayan kimlik bilgileri; ön büro (Staff) görmez.
            (!isStaff && can("reservations.view"), new("KbsDaily", "Günlük KBS", "/Admin/ReservationManagement/KbsDaily", "bi-person-vcard")),
            // İletişim formu mesajları (Heritage): Admin/Manager; ön büro (Staff) kişisel veriyi görmez.
            (!isStaff && can("reservations.view"), new("ContactMessages", "Misafir Mesajları", "/Admin/ContactMessage", "bi-envelope")));

        Add("Rooms", "Odalar", "bi-house-door",
            (can("rooms.view"), new("Rooms", "Odalar", "/Admin/RoomManagement", "bi-house")),
            (can("rooms.view"), new("RoomTypes", "Oda tipleri", "/Admin/RoomType", "bi-houses")),
            (extraServicesEnabled && can("extraservices.view"), new("ExtraServices", "Ek Hizmetler", "/Admin/ExtraService", "bi-stars")),
            (can("features.view"), new("FeatureCatalog", "Oda Olanakları Kataloğu", "/Admin/FeatureCatalog", "bi-collection")));

        // Fiyatlar (23.11.2026): tek sayfa, tek bağlantı (/Admin/Prices: gecelik fiyat, sezonlar, seçenekler, fiyatı dene). Sayfa
        // rooms.view ya da pricing.view ile açılır; bölümler kendi iznine göre görünür. Eski Sezon ve takvim ile Fiyat
        // seçenekleri adresleri bu sayfaya yönlenir. Oda tipleri Odalar grubunda.
        Add("Prices", "Fiyatlar", "bi-tag",
            (can("rooms.view") || can("pricing.view"), new("Prices", "Fiyatlar", "/Admin/Prices", "bi-tag")));

        // Kanal seçimi ile bağlantı kurulumu adım sırasıyla: önce kaynak, sonra iCal ya da Channex.
        Add("Channels", "Satış Kanalları", "bi-diagram-3",
            (isAdmin && (icalEnabled || channexEnabled), new("ChannelSource", "Kanal Kaynağı", "/Admin/ChannelSource", "bi-signpost-split")),
            (icalEnabled && can("calendar.ical"), new("IcalSettings", "Takvim Bağlantıları", "/Admin/Calendar/IcalSettings", "bi-arrow-repeat")),
            (isAdmin && channexEnabled, new("Channex", "Kanal Yönetimi", "/admin/ChannelManager", "bi-diagram-3")));

        Add("Finance", "Finans", "bi-wallet2",
            // Kasa (Heritage Faz 6.2): tahsilat defterinden günlük/aralık özet; rapor yetkisi.
            (can("reports.view"), new("Cash", "Kasa", "/Admin/Cash", "bi-cash-coin")),
            (can("expenses.view"), new("Expenses", "Giderler", "/Admin/Expense", "bi-cash-stack")),
            (can("reports.view"), new("Reports", "Raporlar", "/Admin/Report", "bi-bar-chart")),
            (settings, Section("odeme")));

        // Diller ve Çeviriler üç ekranı (site dilleri, site metinleri, oda çevirileri) sekmeyle bağlar; bağlantı
        // kullanıcının açabildiği ilk ekrana gider.
        var languagesUrl = settings ? SettingsUrl("diller")
            : can("translations.view") ? "/Admin/Translation" : "/Admin/RoomTranslation";
        Add("Website", "Web Sitesi", "bi-globe2",
            // Yayın kapısı yalnız çok kiracılı barındırmada var (tek kiracılı kurulumda site kurulumla açılır).
            (tenantHosting && settings, new("SitePublish", "Yayın Durumu", "/Admin/SitePublish", "bi-rocket-takeoff")),
            (can("pages.view"), new("Pages", "Sayfalar ve Yasal Metinler", "/Admin/PageManagement", "bi-file-earmark-text")),
            (settings, Section("marka")),
            (settings, Section("tema")),
            (settings, Section("iletisim")),
            (!tenantHosting && can("languages.view"), new("Languages", "Dil Yönetimi", "/Admin/Language", "bi-globe")),
            (settings || can("translations.view") || can("roomtranslations.view"),
                new("SiteLanguages", "Diller ve Çeviriler", languagesUrl, "bi-translate")),
            (settings, new("Seo", "Arama ve Google", "/Admin/Seo", "bi-search")));

        Add("Management", "Tesis ve Yönetim", "bi-gear",
            (settings, Section("kurallar")),
            (settings, new("CancellationPolicy", "İptal ve Ön Ödeme", "/Admin/CancellationPolicy", "bi-calendar-x")),
            (settings, Section("sirket")),
            (settings, Section("eposta")),
            (settings, Section("entegrasyonlar")),
            (isAdmin, new("GoogleSheetsSettings", "Google Sheets", "/Admin/GoogleSheetsSettings", "bi-file-earmark-spreadsheet")),
            // Tanım Listeleri (Heritage): kaynak, ödeme yöntemi (Site Ayarları izni) ve gider kategorileri (kendi izni) sekmeleri.
            (settings || can("expensecategories.view"), new("Lookups", "Tanım Listeleri", "/Admin/Lookup", "bi-list-ul")),
            (!tenantHosting && isAdmin, new("Permissions", "Yetkiler", "/Admin/Permission", "bi-shield-lock")),
            (!tenantHosting && can("logs.view"), new("AppLogs", "Sistem Kayıtları", "/Admin/AppLog", "bi-journal-text")),
            (isTenantOwner, new("Personnel", "Personel ve Yetkiler", "/Admin/Personnel", "bi-people")));

        return groups;
    }
}
