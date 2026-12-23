using System.Globalization;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Kültürden bağımsız para biçimleri. Misafir, e-posta ve PDF gösterimi Display ile kuruşu korur. Sunucunun kültürüne bağlı değildir;
/// Linux'ta süreç kültürü Türkçe olmadığından kültürsüz <c>ToString("N2")</c> <c>2,000.00</c> basıyordu.
/// Tutar TL merkezli olduğundan misafir diliyle değişmez.
/// </summary>
public static class MoneyFormat
{
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Tam tutar kuruşsuz, kesirli tutar iki ondalıkla; bütün dillerde tr-TR.</summary>
    public static string Display(decimal amount) => amount.ToString(amount % 1 == 0 ? "N0" : "N2", Culture);

    public static string N0(decimal amount) => amount.ToString("N0", Culture);
    public static string N2(decimal amount) => amount.ToString("N2", Culture);
}
