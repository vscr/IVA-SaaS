using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Vergi dökümünün misafire gösterilen satırları (Heritage TaxLines): onay sayfası ve rezervasyon sihirbazının fiyat dökümü
/// (/Reservation/Quote) bu satırları kullanır. Oranı 0 olan vergi ve tutarı 0 olan ek hizmet satırı basılmaz.
/// E-posta/PDF aynı anahtarlarla kendi sözlüğünden kurar (Application katmanı).
/// </summary>
public static class TaxLines
{
    public sealed record Line(string Label, decimal Amount);

    public static List<Line> For(TaxBreakdown b, ITranslator t)
    {
        var lines = new List<Line> { new(t["tax.net"], b.Net) };
        if (b.VatRate > 0) lines.Add(new(string.Format(t["tax.vat"], TaxPolicy.FormatRate(b.VatRate)), b.Vat));
        if (b.AccommodationRate > 0) lines.Add(new(string.Format(t["tax.accommodation_tax"], TaxPolicy.FormatRate(b.AccommodationRate)), b.AccommodationTax));
        if (b.Extras > 0) lines.Add(new(t["tax.extras"], b.Extras));
        return lines;
    }
}
