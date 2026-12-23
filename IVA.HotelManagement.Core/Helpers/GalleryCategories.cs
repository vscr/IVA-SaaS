using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

// Heritage galeri kategorileri — adres değeri, panel adı, filtre kuralı tek yerde.
// Filtre sunucuda uygulanır (bağlantı, JS gerekmez): 4-3-2 ızgara ve büyütme yalnız basılan görsellerle çalışır.
public static class GalleryCategories
{
    public const string QueryKey = "category";

    /// <summary>Filtrede gösterilme sırası (kategorisiz hariç).</summary>
    public static readonly GalleryCategory[] Ordered = [GalleryCategory.Room, GalleryCategory.Hotel, GalleryCategory.Surroundings];

    /// <summary>Adres değeri: room / hotel / surroundings.</summary>
    public static string Slug(GalleryCategory category) => category.ToString().ToLowerInvariant();

    /// <summary>Misafir çeviri anahtarı (gallery.category.room …).</summary>
    public static string TranslationKey(GalleryCategory category) => $"gallery.category.{Slug(category)}";

    /// <summary>Panel adı (yalnız Türkçe).</summary>
    public static string PanelName(GalleryCategory category) => category switch
    {
        GalleryCategory.Room => "Oda",
        GalleryCategory.Hotel => "Otel",
        GalleryCategory.Surroundings => "Çevre",
        _ => "Kategorisiz"
    };

    /// <summary>Adres değerini çözer; boş, bilinmeyen ya da "none" = filtre yok.</summary>
    public static GalleryCategory? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Ordered.FirstOrDefault(c => string.Equals(Slug(c), value.Trim(), StringComparison.OrdinalIgnoreCase));
        return match == GalleryCategory.None ? null : match;
    }

    /// <summary>Panelden gelen değer: tanımlı değilse kategorisiz.</summary>
    public static GalleryCategory FromInt(int value) =>
        Enum.IsDefined(typeof(GalleryCategory), value) ? (GalleryCategory)value : GalleryCategory.None;

    /// <summary>
    /// Filtre düğmeleri: görsellerde bulunan kategoriler. Tek bir kategori bütün görselleri kapsıyorsa
    /// ("Tümü" ile aynı sonuç) ya da hiç kategori yoksa boş — filtre gösterilmez.
    /// </summary>
    public static IReadOnlyList<GalleryCategory> Available(IEnumerable<GalleryCategory> imageCategories)
    {
        var all = imageCategories.ToList();
        var present = Ordered.Where(c => all.Contains(c)).ToList();
        if (present.Count == 0) return [];
        if (present.Count == 1 && all.All(c => c == present[0])) return [];
        return present;
    }
}
