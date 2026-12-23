using System.Globalization;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Fiyat Planları sayfasının tek cümlelik sonucu (14.11.2026, panel sadeleştirme #6): planın mevcut alanlarından
/// "Standart fiyatın %20 fazlası · İade edilmez · Kahvaltı dahil" gibi bir satır ve isteğe bağlı örnek toplam üretir.
/// Yalnız gösterimdir; fiyat <see cref="RatePlanPricing.Apply"/> ile, sitede ve kayıtta kullanılan aynı hesapla bulunur.
/// Sayfa betiği (wwwroot/js/pages/admin-rate-plan.js) form doldurulurken fiyat ve iade parçasını aynı sözcüklerle yazar.
/// </summary>
public static class RatePlanSummary
{
    public const string Separator = " · ";
    private static readonly CultureInfo Tr = MoneyFormat.Culture;

    /// <summary>Yüzde, Türkçe yazımla ("%12,5").</summary>
    public static string Percent(decimal value) => "%" + Math.Abs(value).ToString("0.##", Tr);

    public static string PriceText(decimal adjustmentPercent) => adjustmentPercent switch
    {
        > 0 => $"Standart fiyatın {Percent(adjustmentPercent)} fazlası",
        < 0 => $"Standart fiyattan {Percent(adjustmentPercent)} ucuz",
        _ => "Standart fiyatla aynı"
    };

    public static string RefundText(bool nonRefundable) =>
        nonRefundable ? "İade edilmez" : "İptal koşulu sezona göre";

    /// <summary>
    /// Öğün: plan tipi seçiliyse onun kapsamı; boşsa Standart'ınki (odanın "Standart fiyata kahvaltı dahil" kutusu).
    /// <paramref name="standardIncludesBreakfast"/> null = odalar farklı (kimi kahvaltılı, kimi değil) ya da oda yok.
    /// </summary>
    public static string MealText(BoardType? board, bool? standardIncludesBreakfast) => board switch
    {
        BoardType.RoomOnly => "Kahvaltı yok",
        BoardType.BedAndBreakfast => "Kahvaltı dahil",
        BoardType.HalfBoard => "Kahvaltı ve akşam yemeği dahil",
        BoardType.FullBoard => "Üç öğün dahil",
        BoardType.AllInclusive => "Her şey dahil",
        null => standardIncludesBreakfast switch
        {
            true => "Kahvaltı dahil",
            false => "Kahvaltı yok",
            null => "Öğün odaya göre"
        },
        _ => "Öğün odaya göre"
    };

    public static string Headline(decimal adjustmentPercent, bool nonRefundable, BoardType? board, bool? standardIncludesBreakfast) =>
        string.Join(Separator, PriceText(adjustmentPercent), RefundText(nonRefundable), MealText(board, standardIncludesBreakfast));

    /// <summary>
    /// Örnek toplam: "3 gece Bungalov 1: 7.500 ₺ → 9.000 ₺". Odanın temel gecelik fiyatıyla hesaplanır (sezon fiyatı
    /// ayrıca değişebilir). Fiyat yoksa ya da plan fiyatı değiştirmiyorsa (yüzde 0) örnek yoktur.
    /// </summary>
    public static string? Example(string roomName, decimal nightlyPrice, int nights, decimal adjustmentPercent)
    {
        if (nightlyPrice <= 0 || nights <= 0 || adjustmentPercent == 0 || string.IsNullOrWhiteSpace(roomName)) return null;
        var standard = nightlyPrice * nights;
        var planned = RatePlanPricing.Apply(standard, adjustmentPercent);
        return $"{nights} gece {roomName.Trim()}: {MoneyFormat.Display(standard)} ₺ → {MoneyFormat.Display(planned)} ₺";
    }

    /// <summary>
    /// Fiyatlar sayfasındaki seçenek satırının kısa açıklaması (23.11.2026): "%10 ucuz · iade edilmez · kahvaltı dahil".
    /// Öğün yalnız seçenekte ayrıca seçildiyse yazılır (boşsa Standart'la aynıdır). Sayfa betiği aynı sözcükleri kullanır.
    /// </summary>
    public static string Short(decimal adjustmentPercent, bool nonRefundable, BoardType? board)
    {
        var parts = new List<string>
        {
            adjustmentPercent switch { > 0 => $"{Percent(adjustmentPercent)} pahalı", < 0 => $"{Percent(adjustmentPercent)} ucuz", _ => "aynı fiyat" },
            nonRefundable ? "iade edilmez" : "iptal koşulu sezona göre"
        };
        if (board != null) parts.Add(Lower(MealText(board, null)));
        return string.Join(Separator, parts);
    }

    /// <summary>Gecelik örnek tutar: "Bungalov: 2.000,00 ₺ → 1.800,00 ₺ / gece" (yüzde 0 ya da fiyat yoksa null).</summary>
    public static string? NightlyExample(string name, decimal nightlyPrice, decimal adjustmentPercent) =>
        nightlyPrice <= 0 || adjustmentPercent == 0 || string.IsNullOrWhiteSpace(name) ? null
            : $"{name.Trim()}: {MoneyFormat.N2(nightlyPrice)} ₺ → {MoneyFormat.N2(RatePlanPricing.Apply(nightlyPrice, adjustmentPercent))} ₺ / gece";

    /// <summary>
    /// Formun altındaki "Misafir görür" satırı: "İade edilmez — 1.800,00 ₺/gece · ücretsiz iptal yok". Tutar örnek gecelik
    /// fiyatla (<see cref="RatePlanPricing.Apply"/>, sitedeki hesap) bulunur; fiyat yoksa yazılmaz.
    /// </summary>
    public static string GuestSees(string? name, decimal nightlyPrice, decimal adjustmentPercent, bool nonRefundable)
    {
        var title = string.IsNullOrWhiteSpace(name) ? "Yeni seçenek" : name.Trim();
        var price = nightlyPrice > 0 ? $" — {MoneyFormat.N2(RatePlanPricing.Apply(nightlyPrice, adjustmentPercent))} ₺/gece" : "";
        return $"{title}{price}{Separator}{(nonRefundable ? "ücretsiz iptal yok" : "iptal koşulu sezona göre")}";
    }

    private static string Lower(string text) => text.Length == 0 ? text : char.ToLower(text[0], Tr) + text[1..];

    /// <summary>Planın rezervasyon sitelerinde satışta olup olmadığı: "sitelerde sat" işaretli ve plan aktif.</summary>
    public static bool OnSites(bool sellOnChannels, bool isActive) => sellOnChannels && isActive;

    /// <summary>
    /// Kayıttan sonra gösterilen kısa bildirim. <paramref name="onSitesBefore"/> null = yeni plan. Rezervasyon sitelerindeki
    /// durum değiştiyse ayrıca söylenir (kanal yöneticisine gönderim arka planda yapılır: "açılacak / kapatılacak").
    /// </summary>
    public static string SavedMessage(string name, bool? onSitesBefore, bool onSitesAfter)
    {
        var text = $"\"{name.Trim()}\" seçeneği {(onSitesBefore == null ? "eklendi" : "kaydedildi")}.";
        if (onSitesBefore != true && onSitesAfter) return text + " Rezervasyon sitelerinde satışa açılacak.";
        if (onSitesBefore == true && !onSitesAfter) return text + " Rezervasyon sitelerinde satışa kapatılacak.";
        return text;
    }
}
