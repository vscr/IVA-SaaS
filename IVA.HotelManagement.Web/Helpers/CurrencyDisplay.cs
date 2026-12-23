namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Rezervasyonun kendi para birimine göre sembol üretir. Uygulama TL-merkezli olduğundan
/// varsayılan/boş değer ₺ kabul edilir; OTA içe aktarımından gelen EUR/USD vb. doğru gösterilir.
/// </summary>
public static class CurrencyDisplay
{
    public static string Symbol(string? code)
    {
        var c = (code ?? string.Empty).Trim().ToUpperInvariant();
        return c switch
        {
            "" or "TL" or "TRY" => "₺",
            "EUR" => "€",
            "USD" => "$",
            "GBP" => "£",
            "SAR" => "SAR ",
            _ => c + " "
        };
    }
}
