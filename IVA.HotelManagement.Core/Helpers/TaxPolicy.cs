using System.Globalization;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Vergi dökümü (Heritage TaxPolicy, 08.10.2026 satış 4. dilim). Oranlar ve gösterim panelden (Site Ayarları → Rezervasyon →
/// Vergi Dökümü); koda oran gömülmez. Fiyatlar vergiler dahildir: döküm toplamdan geriye ayrılır, toplam değişmez.
/// <para>Konaklama bedeli = net + KDV + konaklama vergisi; KDV ve konaklama vergisi net bedel üzerinden
/// (konaklama vergisi KDV matrahına girmez) → net = brüt ÷ (1 + KDV% + KV%). Kuruş farkı oranı sıfır olmayan son
/// kaleme yazılır, satırların toplamı daima brüte eşittir. Ek hizmetler (transfer vb.) ayrılmaz, "vergiler dahil" tek satırdır.</para>
/// Rezervasyonda yalnız oranlar dondurulur (<c>Reservation.TaxVatRate/TaxAccommodationRate</c>); oran sonradan
/// değişse de o rezervasyonun dökümü değişmez. Kapalıyken hiçbir ekran değişmez.
/// </summary>
public sealed record TaxPolicy(bool Enabled, decimal VatRate, decimal AccommodationRate)
{
    public const string EnabledKey = "tax_breakdown_enabled";
    public const string VatRateKey = "tax_vat_rate";
    public const string AccommodationRateKey = "tax_accommodation_rate";

    public const decimal MaxRate = 100m;

    public static TaxPolicy Disabled { get; } = new(false, 0, 0);

    /// <summary>Açık ve en az bir oran sıfırdan büyükse döküm yapılır.</summary>
    public bool Active => Enabled && (VatRate > 0 || AccommodationRate > 0);

    public static TaxPolicy FromSettings(IReadOnlyDictionary<string, string?> settings)
    {
        var vat = ParseRate(settings.GetValueOrDefault(VatRateKey)) ?? 0;
        var acc = ParseRate(settings.GetValueOrDefault(AccommodationRateKey)) ?? 0;
        var enabled = string.Equals(settings.GetValueOrDefault(EnabledKey)?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        return new TaxPolicy(enabled, vat, acc);
    }

    /// <summary>Yüzde oranı okur ("10", "2.5", "2,5"); boş, negatif, 100'den büyük ya da geçersiz → <c>null</c>.</summary>
    public static decimal? ParseRate(string? value)
    {
        var v = value?.Trim().Replace(',', '.');
        if (string.IsNullOrEmpty(v)) return null;
        return decimal.TryParse(v, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var r) && r >= 0 && r <= MaxRate
            ? Math.Round(r, 2) : null;
    }

    public static string FormatRate(decimal rate) => rate.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Rezervasyona dondurulacak oranlar; döküm kapalıysa ikisi de <c>null</c>.</summary>
    public (decimal? Vat, decimal? Accommodation) Snapshot() => Active ? (VatRate, AccommodationRate) : (null, null);
}

/// <summary>Bir toplamın vergi dökümü. <see cref="Total"/> = Net + Vat + AccommodationTax + Extras.</summary>
public sealed record TaxBreakdown(
    decimal VatRate, decimal AccommodationRate, decimal Net, decimal Vat, decimal AccommodationTax, decimal Extras)
{
    public decimal Total => Net + Vat + AccommodationTax + Extras;

    /// <summary>Dondurulmuş oranlarla döküm; oranlar yoksa (döküm kapalıyken alınmış rezervasyon) <c>null</c>.</summary>
    public static TaxBreakdown? Of(decimal? vatRate, decimal? accommodationRate, decimal accommodationGross, decimal extrasGross)
    {
        if (vatRate is not { } v || accommodationRate is not { } a || (v <= 0 && a <= 0)) return null;
        var gross = Math.Max(0, accommodationGross);
        var net = Math.Round(gross / (1 + v / 100m + a / 100m), 2, MidpointRounding.AwayFromZero);
        // Kuruş farkı oranı sıfır olmayan son kaleme yazılır (oranı 0 olan kalem 0,01 göstermesin).
        decimal vat, acc;
        if (a > 0)
        {
            vat = Math.Round(net * v / 100m, 2, MidpointRounding.AwayFromZero);
            acc = gross - net - vat;
        }
        else
        {
            vat = gross - net;
            acc = 0;
        }
        return new TaxBreakdown(v, a, net, vat, acc, Math.Max(0, extrasGross));
    }

    /// <summary>
    /// Kayıtlı rezervasyon(lar)ın dökümü: her biri kendi dondurulmuş oranıyla ayrılır, sonra toplanır. Biri dökümsüzse
    /// (oranı yok) ya da oranlar farklıysa <c>null</c> — eksik/karışık döküm gösterilmez. Toplam = Σ TotalPrice.
    /// </summary>
    public static TaxBreakdown? ForReservations(IEnumerable<(decimal? VatRate, decimal? AccommodationRate, decimal TotalPrice, decimal ExtrasTotal)> rows)
    {
        TaxBreakdown? sum = null;
        foreach (var r in rows)
        {
            var b = Of(r.VatRate, r.AccommodationRate, r.TotalPrice - r.ExtrasTotal, r.ExtrasTotal);
            if (b == null) return null;
            if (sum == null) { sum = b; continue; }
            if (sum.VatRate != b.VatRate || sum.AccommodationRate != b.AccommodationRate) return null;
            sum = sum with { Net = sum.Net + b.Net, Vat = sum.Vat + b.Vat, AccommodationTax = sum.AccommodationTax + b.AccommodationTax, Extras = sum.Extras + b.Extras };
        }
        return sum;
    }

    public static TaxBreakdown? Of(TaxPolicy policy, decimal accommodationGross, decimal extrasGross)
    {
        var (v, a) = policy.Snapshot();
        return Of(v, a, accommodationGross, extrasGross);
    }
}
