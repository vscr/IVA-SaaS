using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Ödeme Yöntemleri sayfasının durumu (16.11.2026): sayfa ilk çizimde bunu basar, kartlar kaydedince sunucu aynısını JSON
/// olarak döner (SiteSettingsController.PaymentResultAsync) ve admin-sitesettings-payment.js ekranı ondan yeniden çizer.
/// "Misafire açık" kuralı misafir sihirbazı ve yayın kontrolüyle aynıdır (PaymentMethods.OfflineOffered, PublishReadiness).
/// </summary>
public sealed record PaymentMethodsState(
    bool Granted,
    bool OnlineEnabled,
    bool CardPaused,
    bool BankSwitch,
    bool HasIban,
    bool BankOffered,
    bool PayAtHotel,
    bool WesternUnion)
{
    public static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Misafir en az bir yolla ödeyebiliyor mu (yayın kontrolü "Misafir ödeme yolu" ile aynı).</summary>
    public bool AnyOffered => OnlineEnabled || BankOffered || PayAtHotel || WesternUnion;

    public static PaymentMethodsState From(IReadOnlyDictionary<string, string?> settings, bool onlineAvailable, bool cardPaused)
    {
        var granted = settings.GetValueOrDefault("payment_online_enabled") == "true";
        var offered = PaymentMethods.OfflineOffered(settings);
        return new PaymentMethodsState(
            Granted: granted,
            OnlineEnabled: granted && onlineAvailable,
            CardPaused: granted && cardPaused,
            BankSwitch: PaymentMethods.BankTransferSwitchOn(settings),
            HasIban: !string.IsNullOrWhiteSpace(settings.GetValueOrDefault("payment_bank_iban")),
            BankOffered: offered.Contains(PaymentMethods.BankTransfer),
            PayAtHotel: offered.Contains(PaymentMethods.PayAtHotel),
            WesternUnion: offered.Contains(PaymentMethods.WesternUnion));
    }
}
