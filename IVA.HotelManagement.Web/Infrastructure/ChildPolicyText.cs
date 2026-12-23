using System.Globalization;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Çocuk politikasının misafire gösterilen metinleri (03.10.2026, 3.2/K4): Klasik ve Wizard rezervasyon ekranı,
/// onay sayfası aynı metinleri kullanır. Ücret tutarı odaya göre değiştiği için bant metni yalnız "ücretli/ücretsiz"
/// der; tutarın kendisi fiyat dökümündeki "Çocuk ücreti" satırındadır.
/// </summary>
public static class ChildPolicyText
{
    /// <summary>"3" ya da "3–6".</summary>
    public static string Range(ChildPolicy policy, int index)
    {
        var min = policy.MinAgeOf(index);
        var max = policy.Bands[index].MaxAge;
        return min == max ? min.ToString(CultureInfo.InvariantCulture) : $"{min}–{max}";
    }

    public static List<string> Bands(ChildPolicy policy, ITranslator t) =>
        policy.Bands.Select((b, i) => string.Format(
            t[b.Kind == ChildFeeKind.Free || b.Amount <= 0 ? "child.band_free" : "child.band_paid"], Range(policy, i))).ToList();

    /// <summary>Kayıttaki yaşlar "3, 8"; yaşsız kayıtta <c>null</c>.</summary>
    public static string? Ages(string? childAges)
    {
        var ages = ChildPolicy.ParseAges(childAges);
        return ages is { Count: > 0 } ? string.Join(", ", ages) : null;
    }

    /// <summary>Yaş seçicinin istemci ayarı (Klasik + Wizard + panel formları).</summary>
    public static object ClientConfig(ChildPolicy policy, ITranslator t) => new
    {
        maxAge = policy.MaxChildAge,
        ageLabel = t["child.age_label"],
        agePlaceholder = t["child.age_placeholder"],
        ageOption = t["child.age_option"],
        agesRequired = t["reservation.err.child_ages_required"],
        childFee = t["child.fee"]
    };
}
