using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace IVA.HotelManagement.Core.Helpers;

// CMS sayfaları kök adreste yayınlanır (/hakkimizda, /en/hakkimizda). Sayfa adresinin uygulamanın
// kendi yollarını gölgeleyebileceği tek yer burası; slug hem KAYITTA hem ROTA eşleşmesinde bu
// kurallardan geçer. Kayıtta reddetmek tek başına yetmez: yeni bir controller eski bir slug ile
// çakışabilir. Bu yüzden Web başlangıçta bütün controller adlarını RegisterReserved ile ekler.
public static class PageSlug
{
    public const int MaxLength = 120;

    // Controller dışındaki kök yollar: statik klasörler, sabit uçlar ve SaaS önekleri.
    private static readonly string[] Fixed =
    [
        "admin", "api", "account", "agency", "platform", "setup", "hazirlaniyor", "page", "pages",
        "media", "payment", "reservation", "room", "rooms", "legal", "error", "health", "iletisim",
        "css", "js", "lib", "images", "uploads", "fonts", "favicon", "hubs",
        "robots.txt", "sitemap.xml", "favicon.ico", "manifest.json", "admin.webmanifest", "sw-admin.js", "web.config"
    ];

    private static readonly ConcurrentDictionary<string, byte> Reserved =
        new(Fixed.Select(x => new KeyValuePair<string, byte>(x, 0)), StringComparer.OrdinalIgnoreCase);

    /// <summary>Kök seviyede kullanılan adları (controller adları gibi) rezerve listesine ekler.</summary>
    public static void RegisterReserved(IEnumerable<string> names)
    {
        foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n)))
            Reserved.TryAdd(name.Trim(), 0);
    }

    // İki harfli adlar (tr, en, ar, de…) dil öneki olarak LanguageMiddleware'de tüketilir.
    private static bool LooksLikeLanguagePrefix(string slug) =>
        slug.Length == 2 && char.IsAsciiLetter(slug[0]) && char.IsAsciiLetter(slug[1]);

    public static bool IsReserved(string? slug) =>
        !string.IsNullOrWhiteSpace(slug)
        && (Reserved.ContainsKey(slug.Trim()) || LooksLikeLanguagePrefix(slug.Trim()));

    public static IReadOnlyCollection<string> ReservedNames => Reserved.Keys.ToArray();

    /// <summary>
    /// Serbest metinden URL'e uygun slug üretir: Türkçe harfler karşılığına çevrilir,
    /// harf/rakam dışındaki her şey tek tireye iner, baş/son tireler atılır.
    /// </summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        var lowered = input.Trim().ToLowerInvariant();

        var mapped = new StringBuilder(lowered.Length);
        foreach (var ch in lowered)
        {
            mapped.Append(ch switch
            {
                'ı' or 'İ' => 'i',
                'ğ' => 'g',
                'ü' => 'u',
                'ş' => 's',
                'ö' => 'o',
                'ç' => 'c',
                _ => ch
            });
        }

        // Kalan aksanlı harfler (é, ñ, â...) temel harfe indirilir
        var decomposed = mapped.ToString().Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(decomposed.Length);
        var lastWasDash = true;   // baştaki tireleri engeller
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;

            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasDash = false;
            }
            else if (!lastWasDash)
            {
                sb.Append('-');
                lastWasDash = true;
            }
        }

        var slug = sb.ToString().Trim('-');
        return slug.Length > MaxLength ? slug[..MaxLength].Trim('-') : slug;
    }

    /// <summary>Rota eşleşmesi ve kayıt için geçerlilik: küçük harf, rakam ve tire; rezerve değil.</summary>
    public static bool IsValid(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug) || slug.Length > MaxLength)
            return false;

        if (slug[0] == '-' || slug[^1] == '-' || slug.Contains("--"))
            return false;

        foreach (var ch in slug)
        {
            if (!char.IsAsciiDigit(ch) && !char.IsAsciiLetterLower(ch) && ch != '-')
                return false;
        }

        return !IsReserved(slug);
    }
}
