using System.Globalization;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

public static class ExtraServicePrice
{
    public const decimal Maximum = 9999999999999999.99m;
    public const string Error = "Fiyat sıfır veya pozitif, en fazla iki ondalıklı olmalıdır. Ondalık ayırıcı olarak nokta kullanın.";

    public static bool IsValid(decimal price) => price >= 0 && price <= Maximum && decimal.Round(price, 2) == price;

    // HTML number inputs submit invariant decimals. Never interpret a comma as a thousands separator.
    public static bool TryParse(string? text, out decimal price) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out price) && IsValid(price);

    /// <summary>
    /// Bir ek hizmetin bu konaklamaya eklediği tutar. Kayıt (ReservationService), fiyat dökümü ve sihirbazdaki hizmet
    /// kartı AYNI hesabı kullanır: yetişkin başı/gece → birim × yetişkin × gece (çocuklar sayılmaz); sabit → birim fiyat (oda başına bir kez).
    /// </summary>
    public static decimal StayAmount(ExtraServicePricingType pricingType, decimal unitPrice, int adults, int nights) =>
        pricingType == ExtraServicePricingType.PerPersonPerNight
            ? unitPrice * Math.Max(0, adults) * Math.Max(0, nights)
            : unitPrice;
}
