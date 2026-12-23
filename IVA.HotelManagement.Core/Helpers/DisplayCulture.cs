using System.Globalization;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Misafire gösterilen tarih/sayı biçimi için dil kodundan kültür üretir.
/// </summary>
/// <remarks>
/// <c>ar-SA</c> varsayılan olarak Hicri (Umm al-Qura) takvim kullanır: giriş tarihi Arapça
/// sayfada "14 ربيع الآخر 1448" gibi, Miladi takvimden tamamen farklı basılıyordu. Arapça
/// kültür Miladi takvime zorlanır; ay ve gün adları Arapça kalır. PDF bunu kendi içinde
/// yapıyordu, onay ve takip sayfaları yapmıyordu — tek kaynak burası.
/// </remarks>
public static class DisplayCulture
{
    public static CultureInfo For(string? lang)
    {
        switch (lang)
        {
            case "en":
                return new CultureInfo("en-US");
            case "ar":
                var ar = (CultureInfo)new CultureInfo("ar-SA").Clone();
                ar.DateTimeFormat.Calendar = new GregorianCalendar();
                return ar;
            default:
                return new CultureInfo("tr-TR");
        }
    }
}
