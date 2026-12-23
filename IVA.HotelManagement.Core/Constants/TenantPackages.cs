namespace IVA.HotelManagement.Core.Constants;

/// <summary>
/// Satılan paketler. Standart her otelde bulunan ürünün kendisidir; Premium, seçilebilir ek özellikleri açar.
/// Yeni paket eklenecekse <see cref="All"/> ve <see cref="Resolve"/> birlikte genişletilir.
/// </summary>
public static class TenantPackages
{
    public const string Standard = "Standart";
    public const string Premium = "Premium";
    public static readonly IReadOnlyList<string> All = [Standard, Premium];

    /// <summary>Paket adından bağımsız her otelde açık modüller.</summary>
    public static readonly IReadOnlyList<string> IncludedModules =
        [ModuleKeys.IcalSync, ModuleKeys.Agency, ModuleKeys.ExtraServices, ModuleKeys.PdfConfirmation];

    /// <summary>Yalnız Premium pakette seçilebilen modüller (ekrandaki sırayla).</summary>
    public static readonly IReadOnlyList<string> PremiumModules =
        [ModuleKeys.ChannelChannex, ModuleKeys.OnlinePayment, ModuleKeys.PassportOcr];

    /// <summary>Henüz geliştirilmediği için ekranda "Yakında" gösterilen Premium özellik; yetki anahtarı yoktur.</summary>
    public const string ComingSoonEInvoice = "E-Fatura modülü";

    /// <summary>Standart paket kartında listelenen ürün kapsamı.</summary>
    public static readonly IReadOnlyList<string> StandardFeatures =
    [
        "Rezervasyon ve takvim yönetimi", "Oda ve fiyat yönetimi", "Otel web sitesi", "Raporlar",
        ModuleKeys.Labels[ModuleKeys.ExtraServices], ModuleKeys.Labels[ModuleKeys.PdfConfirmation],
        ModuleKeys.Labels[ModuleKeys.Agency], ModuleKeys.Labels[ModuleKeys.IcalSync]
    ];

    /// <summary>
    /// Kayıtlı paket adını ve yetkileri geçerli pakete çevirir. Premium yetkisi taşıyan eski serbest adlı
    /// kayıtlar Premium sayılır; böylece hiçbir otelin açık özelliği ekranda Standart gibi görünmez.
    /// </summary>
    public static string Resolve(string? packageName, IEnumerable<string> allowedModules) =>
        string.Equals(packageName?.Trim(), Premium, StringComparison.OrdinalIgnoreCase)
        || allowedModules.Any(m => PremiumModules.Contains(m, StringComparer.OrdinalIgnoreCase))
            ? Premium : Standard;

    /// <summary>Formdan gelen paketi doğrular; boş değer varsayılan Standart pakettir.</summary>
    public static string Normalize(string? packageName)
    {
        if (string.IsNullOrWhiteSpace(packageName)) return Standard;
        return All.FirstOrDefault(p => p.Equals(packageName.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Geçersiz paket seçimi.");
    }

    /// <summary>Premium dışındaki seçimleri reddeder; Standart pakette seçim yok sayılır.</summary>
    public static string[] NormalizeSelection(string package, IEnumerable<string>? modules)
    {
        if (package != Premium) return [];
        var selected = (modules ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Any(m => m == null || !PremiumModules.Contains(m, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Geçersiz modül seçimi.");
        return selected.Select(m => m.ToLowerInvariant()).ToArray();
    }
}
