namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Otelin misafir sitesinde açık diller (<see cref="SettingKey"/>, ör. "tr,en"). Çok kiracılı modda dil satırları
/// (Languages) GLOBAL olduğundan bir otelin dil seçimi bu ayarla tutulur; global tabloya dokunulmaz.
/// <b>Ayar yoksa ya da boşsa kısıt yoktur</b>: bütün aktif diller açıktır. Böylece ayarı hiç yazılmamış mevcut oteller
/// bugünkü gibi çalışır. Varsayılan dil (TR) her zaman açıktır.
/// </summary>
public static class SiteLanguages
{
    public const string SettingKey = "site_languages";

    /// <summary>Kısıt kümesi; ayar yok/boşsa <c>null</c> (kısıt yok).</summary>
    public static IReadOnlySet<string>? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var codes = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToLowerInvariant())
            .Where(c => c.Length is >= 2 and <= 10 && c.All(ch => char.IsAsciiLetterLower(ch) || ch == '-'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return codes.Count == 0 ? null : codes;
    }

    /// <summary>Dil bu otelin sitesinde açık mı? Varsayılan dil ve kısıtsız otel için her zaman evet.</summary>
    public static bool Allows(IReadOnlySet<string>? allowed, string code, bool isDefault) =>
        allowed == null || isDefault || allowed.Contains(code);

    /// <summary>Kayıt biçimi: varsayılan dil başta, tekrarsız, küçük harf.</summary>
    public static string Serialize(string defaultCode, IEnumerable<string> extraCodes) =>
        string.Join(",", new[] { defaultCode }.Concat(extraCodes)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToLowerInvariant())
            .Distinct());
}
