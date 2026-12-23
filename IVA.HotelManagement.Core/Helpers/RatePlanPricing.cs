namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage: fiyat planının tutarı Standart tutardan yüzdeyle türetilir. Oda bedeli ve çocuk ücreti AYRI uygulanır (her
/// biri tam liraya yuvarlanır); ek hizmetler plandan etkilenmez. Arama kartı, form özeti ve kayıt bu tek hesabı
/// kullanır — ekranda görülen ile kaydedilen ayrışmaz.
/// </summary>
public static class RatePlanPricing
{
    public const decimal MinPercent = -90m;
    public const decimal MaxPercent = 100m;

    public static bool IsValidPercent(decimal percent) => percent >= MinPercent && percent <= MaxPercent;

    public static decimal Apply(decimal amount, decimal percent) =>
        percent == 0 || amount == 0 ? amount : Math.Round(amount * (100m + percent) / 100m, 0, MidpointRounding.AwayFromZero);

    /// <summary>Oda bedeli + çocuk ücreti (planlı toplam).</summary>
    public static decimal Stay(decimal roomTotal, decimal childFee, decimal percent) =>
        Apply(roomTotal, percent) + Apply(childFee, percent);
}
