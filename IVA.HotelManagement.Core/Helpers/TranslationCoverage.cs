namespace IVA.HotelManagement.Core.Helpers;

// Heritage T3e: "Bu dil ne kadar hazır?" sorusunun tek cevabı.
// Panelde farklı yerlerde (Oda Çevirileri, Bugün) farklı sayılar görünmesin
// diye hesap burada toplandı ve saf tutuldu.
//
// ⚠️ Varsayılan dil (TR) her zaman %100 sayılır: içerik zaten o dilde giriliyor, ayrı bir
// çeviri kaydı yok. Aksi halde "Türkçe %0 çevrilmiş" gibi anlamsız bir sonuç çıkardı.
// Gate = misafirin rezervasyon kararını etkileyen kalem (oda metinleri, oda tipleri, yasal metinler, iptal koşulları).
// Dil bu kalemlerde eksikken etkinleştirilmek istenirse panel uyarır; Bugün sayfası aktif dillerin eksiğini gösterir.
public sealed record CoverageItem(string Label, int Done, int Total, bool Gate = false)
{
    public int Missing => Total - Done < 0 ? 0 : Total - Done;

    public int Percent => Total <= 0 ? 100 : (int)Math.Round(Done * 100.0 / Total);

    public bool IsComplete => Missing == 0;
}

public sealed record LanguageCoverage(
    string LanguageCode,
    string LanguageName,
    bool IsDefault,
    IReadOnlyList<CoverageItem> Items)
{
    public int TotalDone => Items.Sum(i => i.Done);
    public int TotalCount => Items.Sum(i => i.Total);
    public int TotalMissing => Items.Sum(i => i.Missing);

    public int Percent => TotalCount <= 0 ? 100 : (int)Math.Round(TotalDone * 100.0 / TotalCount);

    public bool IsComplete => TotalMissing == 0;

    /// <summary>Dil sitede açık mı (pasif dil yalnız çeviri hazırlığı için listelenir).</summary>
    public bool IsActive { get; init; } = true;

    /// <summary>Kapı kalemlerinden eksik olanlar (bkz. <see cref="CoverageItem.Gate"/>).</summary>
    public IReadOnlyList<CoverageItem> GateMissing => Items.Where(i => i.Gate && !i.IsComplete).ToList();

    /// <summary>Panelde renk seçimi için: tam / yarıdan çok / az.</summary>
    public string Level => Percent >= 100 ? "full" : Percent >= 50 ? "partial" : "low";
}

public static class TranslationCoverage
{
    /// <summary>
    /// Varsayılan dil için tüm kalemler tam sayılır — içerik zaten o dilde giriliyor.
    /// </summary>
    public static LanguageCoverage ForDefaultLanguage(
        string code, string name, IReadOnlyList<CoverageItem> shape) =>
        new(code, name, IsDefault: true,
            shape.Select(i => i with { Done = i.Total }).ToList());
}
