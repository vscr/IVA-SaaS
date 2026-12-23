namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Misafir sitesi üst menüsü (docs/GUEST_HEADER_EFFECTS.md §2): "Keşfet" bölme kuralı, etkin sayfa işareti ve dil
/// değiştirme adresi. Migration'sız alt menü: menüde gösterilen CMS sayfası 3'ten fazlaysa ilk 2'si üst düzeyde kalır,
/// kalanlar "Keşfet" açılır menüsüne girer. Sıra paneldeki sıradır (SortOrder).
/// </summary>
public static class SiteMenu
{
    /// <summary>Bu sayıdan FAZLA CMS sayfası menüdeyse "Keşfet" açılır menüsü kurulur.</summary>
    public const int ExploreThreshold = 3;

    /// <summary>"Keşfet" kurulduğunda üst düzeyde kalan CMS sayfası sayısı.</summary>
    public const int TopLevelWhenSplit = 2;

    public static (IReadOnlyList<T> TopLevel, IReadOnlyList<T> Explore) Split<T>(IReadOnlyList<T> pages)
    {
        if (pages.Count <= ExploreThreshold) return (pages, []);
        return (pages.Take(TopLevelWhenSplit).ToList(), pages.Skip(TopLevelWhenSplit).ToList());
    }

    /// <summary>
    /// Bağlantının bulunulan sayfayla ilişkisi: aynı adres "page", bölüm altı (yalnız <paramref name="section"/>, ör.
    /// /Room → /Room/Details/5) "true", ilgisiz null. Büyük/küçük harf ve sondaki / yok sayılır; sorgu dizesi
    /// karşılaştırılmaz.
    /// </summary>
    public static string? Current(string? currentPath, string linkPath, bool section = false)
    {
        var current = Normalize(currentPath);
        var link = Normalize(linkPath);
        if (string.Equals(current, link, StringComparison.OrdinalIgnoreCase)) return "page";
        if (section && link != "/" && current.StartsWith(link + "/", StringComparison.OrdinalIgnoreCase)) return "true";
        return null;
    }

    /// <summary>Aynı sayfanın başka dildeki adresi: TR prefix'siz, diğer diller /en, /ar ile başlar.</summary>
    public static string SwitchLanguageUrl(string? currentPath, string currentLang, string newLang)
    {
        var path = string.IsNullOrEmpty(currentPath) ? "/" : currentPath;
        string stripped;
        if (path.StartsWith($"/{currentLang}/", StringComparison.OrdinalIgnoreCase))
            stripped = path[(currentLang.Length + 1)..];
        else if (path.Equals($"/{currentLang}", StringComparison.OrdinalIgnoreCase))
            stripped = "/";
        else
            stripped = path;

        if (newLang.Equals("tr", StringComparison.OrdinalIgnoreCase))
            return stripped == "" ? "/" : stripped;
        return stripped == "/" ? $"/{newLang}" : $"/{newLang}{stripped}";
    }

    private static string Normalize(string? path)
    {
        var value = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        var query = value.IndexOfAny(['?', '#']);
        if (query >= 0) value = value[..query];
        if (!value.StartsWith('/')) value = "/" + value;
        return value.Length > 1 ? value.TrimEnd('/') : value;
    }
}
