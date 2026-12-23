namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Heritage: işletme adının koddaki tek kaynağı. Otel adı hiçbir yerde sabit değildir:
/// <c>site_name</c> ayarından, o boşsa <c>legal_company_title</c>'dan gelir.
/// SaaS farkı: ikisi de boşsa (ya da kurulum varsayılanı "Hotel Management" duruyorsa) çağıranın verdiği
/// tenant adı kullanılır; o da yoksa metinler markasız kalır.
/// </summary>
public static class SiteBranding
{
    public const string NameKey = "site_name";
    public const string CompanyTitleKey = "legal_company_title";

    /// <summary>Ürünün kendi adı; yalnız yönetim/giriş ekranlarında yedek.</summary>
    public const string ProductName = "IVA";

    // Eski kurulum tohumunun site_name değeri; otel adı sayılmaz.
    private const string SeedPlaceholder = "Hotel Management";

    /// <summary>İşletme adı; ayarlanmamışsa tenant adı, o da yoksa boş metin.</summary>
    public static string Name(IReadOnlyDictionary<string, string?> settings, string? tenantName = null)
    {
        if (settings.TryGetValue(NameKey, out var name) && !string.IsNullOrWhiteSpace(name)
            && !name.Trim().Equals(SeedPlaceholder, StringComparison.OrdinalIgnoreCase))
            return name!.Trim();
        if (settings.TryGetValue(CompanyTitleKey, out var company) && !string.IsNullOrWhiteSpace(company))
            return company!.Trim();
        return tenantName?.Trim() ?? string.Empty;
    }

    /// <summary>"Rezervasyon Onayı" → "Rezervasyon Onayı - Otel Adı"; ad yoksa metin değişmez.</summary>
    public static string WithName(string text, string name)
        => string.IsNullOrWhiteSpace(name) ? text : $"{text} - {name.Trim()}";

    /// <summary>
    /// Yönetim/giriş ekranları için ad: otel adı yoksa ürün adına düşer. Misafire görünen yüzeylerde
    /// bunu değil <see cref="Name"/>'i kullan.
    /// </summary>
    public static string NameOrProduct(IReadOnlyDictionary<string, string?> settings, string? tenantName = null)
    {
        var name = Name(settings, tenantName);
        return string.IsNullOrWhiteSpace(name) ? ProductName : name;
    }

    /// <summary>Logo yazısını iki parçaya böler (ilk kelime + kalanı); ad tek kelimeyse ikinci parça boş.</summary>
    public static (string First, string Second) SplitForDisplay(string? name)
    {
        var n = (name ?? string.Empty).Trim();
        if (n.Length == 0) return (string.Empty, string.Empty);

        var i = n.IndexOf(' ');
        return i < 0 ? (n, string.Empty) : (n[..i], n[(i + 1)..].Trim());
    }
}
