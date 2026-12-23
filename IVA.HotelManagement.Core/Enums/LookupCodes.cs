namespace IVA.HotelManagement.Core.Enums;

/// <summary>
/// Heritage tanım listeleri (27.09.2026): panelden yönetilen rezervasyon kaynağı ve ödeme yöntemi (eskiden enum).
/// Değerler otelin <c>LookupItems</c> tablosunda; kayıtlar (rezervasyon, tahsilat satırı) yalnız kodu tutar.
/// SaaS: gider kategorileri hedefte zaten ayrı tablo (<see cref="Entities.ExpenseCategory"/>); Tanım Listeleri ekranının
/// "Gider Kategorileri" sekmesi o tabloyu yönetir, burada tür olarak yer almaz.
/// </summary>
public enum LookupKind
{
    ReservationSource = 1,
    PaymentMethod = 2
}

/// <summary>
/// Eskiden enum olan kaynakların <b>sistem kodları</b>. Veritabanında enum zamanında da ad metin olarak duruyordu;
/// kodlar birebir aynı, veri taşınmadı. Yazılımın anlam yüklediği her değer burada sabittir; adları ve yeni değerler
/// panelden yönetilir. Kod listede yoksa ad olarak kodun kendisi gösterilir.
/// </summary>
public static class ReservationSources
{
    public const string Direct = "Direct";       // web sitesi / elden
    public const string Booking = "Booking";     // iCal + Channex
    public const string Airbnb = "Airbnb";       // iCal + Channex
    public const string Referral = "Referral";
    public const string Hotels = "Hotels";       // Channex (Hotels.com / Expedia)
    public const string Other = "Other";         // Channex: tanınmayan kanal
    public const string Agency = "Agency";       // acente portalı
}

public static class PaymentMethods
{
    public const string Cash = "Cash";
    public const string BankTransfer = "BankTransfer";
    public const string BookingPayment = "BookingPayment";
    public const string AirbnbPayment = "AirbnbPayment";
    public const string HotelsPayment = "HotelsPayment";
    public const string WesternUnion = "WesternUnion";
    public const string CreditCard = "CreditCard";   // online ödeme akışı
    public const string PayAtHotel = "PayAtHotel";   // misafir girişte öder; otel ayarıyla açılır, zaman aşımına uğramaz
    public const string Other = "Other";

    /// <summary>Otelde ödeme seçeneğini açan site ayarı (varsayılan kapalı).</summary>
    public const string PayAtHotelSettingKey = "payment_pay_at_hotel_enabled";

    /// <summary>
    /// Havale / EFT anahtarı (Ödeme Yöntemleri sayfası, 16.11.2026). Ayar yoksa açık sayılır: bugünkü oteller IBAN girdiyse
    /// havale sunmaya devam eder. Kapatılınca IBAN silinmez, yalnız misafirden gizlenir. IBAN olmadan açılmaz.
    /// </summary>
    public const string BankTransferEnabledSettingKey = "payment_bank_transfer_enabled";

    /// <summary>Havale anahtarı açık mı (ayar yoksa açık). IBAN ayrıca gerekir; bkz. <see cref="OfflineOffered"/>.</summary>
    public static bool BankTransferSwitchOn(IReadOnlyDictionary<string, string?> settings) =>
        !string.Equals(settings.GetValueOrDefault(BankTransferEnabledSettingKey)?.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Misafirin sitede seçebildiği yöntemler (kart, ödeme modülü açıksa; otelde ödeme, otel ayarı açıksa gösterilir).</summary>
    public static readonly IReadOnlyList<string> GuestSelectable = new[] { BankTransfer, WesternUnion, CreditCard, PayAtHotel };

    /// <summary>
    /// Kart dışında misafire bugün sunulabilecek yöntemler. Havale IBAN, Western Union alıcı adı olmadan sunulmaz:
    /// misafire "2 saat içinde ödeyin" deyip ödeyeceği hesabı göstermemek rezervasyonu kendiliğinden iptale götürür.
    /// Havale ayrıca otelin havale anahtarı kapalıysa sunulmaz (<see cref="BankTransferEnabledSettingKey"/>).
    /// </summary>
    public static IReadOnlyList<string> OfflineOffered(IReadOnlyDictionary<string, string?> settings)
    {
        var offered = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("payment_bank_iban")) && BankTransferSwitchOn(settings)) offered.Add(BankTransfer);
        if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("payment_wu_receiver_name"))) offered.Add(WesternUnion);
        if (string.Equals(settings.GetValueOrDefault(PayAtHotelSettingKey), "true", StringComparison.OrdinalIgnoreCase)) offered.Add(PayAtHotel);
        return offered;
    }
}

/// <summary>
/// Varsayılan tanımlar (Heritage). <see cref="Definition.Protected"/> olanlar yazılımın var olmasına dayandığı kodlardır
/// (misafir/acente/online ödeme akışı, Channex'in tanımadığı kanal): silinemez, pasife alınamaz, tohum her açılışta eksikse
/// geri ekler. Diğerleri (OTA'lar …) yalnız otelin ilk kurulumunda eklenir ve panelden silinebilir — silinen bir daha gelmez.
/// OTA tanımı silinse de iCal/Channex aynı kodla kayıt yazar; ekranda kod görünür.
/// </summary>
public static class LookupCodes
{
    public const int CodeMaxLength = 20;   // Reservations.Source/PaymentMethod, PaymentEntries.Method varchar(20)
    public const int NameMaxLength = 100;

    public sealed record Definition(LookupKind Kind, string Code, string NameTr, int SortOrder, bool Protected);

    public static readonly IReadOnlyList<Definition> System = new Definition[]
    {
        new(LookupKind.ReservationSource, ReservationSources.Direct, "Direkt", 10, true),
        new(LookupKind.ReservationSource, ReservationSources.Booking, "Booking.com", 20, false),
        new(LookupKind.ReservationSource, ReservationSources.Airbnb, "Airbnb", 30, false),
        new(LookupKind.ReservationSource, ReservationSources.Hotels, "Hotels.com", 40, false),
        new(LookupKind.ReservationSource, ReservationSources.Agency, "Acente", 50, true),
        new(LookupKind.ReservationSource, ReservationSources.Referral, "Referans", 60, false),
        new(LookupKind.ReservationSource, ReservationSources.Other, "Diğer", 1000, true),

        new(LookupKind.PaymentMethod, PaymentMethods.Cash, "Nakit", 10, true),
        new(LookupKind.PaymentMethod, PaymentMethods.BankTransfer, "Banka Havalesi", 20, true),
        new(LookupKind.PaymentMethod, PaymentMethods.CreditCard, "Kredi Kartı", 30, true),
        new(LookupKind.PaymentMethod, PaymentMethods.WesternUnion, "Western Union", 40, true),
        new(LookupKind.PaymentMethod, PaymentMethods.PayAtHotel, "Otelde Ödeme", 45, true),
        new(LookupKind.PaymentMethod, PaymentMethods.BookingPayment, "Booking.com Ödeme", 50, false),
        new(LookupKind.PaymentMethod, PaymentMethods.AirbnbPayment, "Airbnb Ödeme", 60, false),
        new(LookupKind.PaymentMethod, PaymentMethods.HotelsPayment, "Hotels.com Ödeme", 70, false),
        new(LookupKind.PaymentMethod, PaymentMethods.Other, "Diğer", 1000, true),
    };

    /// <summary>Kanal (OTA) kodu mu? Panelde "OTA" etiketi; kanal kullanılmıyorsa silinebilir.</summary>
    public static bool IsOta(string? code) => code is ReservationSources.Booking or ReservationSources.Airbnb or ReservationSources.Hotels
        or PaymentMethods.BookingPayment or PaymentMethods.AirbnbPayment or PaymentMethods.HotelsPayment;

    /// <summary>Silinemez / pasife alınamaz kod mu?</summary>
    public static bool IsProtected(LookupKind kind, string? code) =>
        code != null && System.Any(d => d.Kind == kind && d.Code == code && d.Protected);

    /// <summary>Tanım listesi olmayan yerlerde (tohum öncesi, testler) varsayılan Türkçe ad; bilinmeyen kod olduğu gibi.</summary>
    public static string DefaultName(LookupKind kind, string? code) =>
        string.IsNullOrEmpty(code) ? "—" : System.FirstOrDefault(d => d.Kind == kind && d.Code == code)?.NameTr ?? code;
}
