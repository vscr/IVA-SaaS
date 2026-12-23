using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace IVA.HotelManagement.Web.Infrastructure;

// İşlem sonucu bildirimleri (13.11.2026): platform konsolu, otel paneli ve kurulum sihirbazında her işlem sonucu
// yalnız kısa bildirim (toast) olarak gösterilir. Denetleyiciler eskisi gibi TempData'ya yazar; düzen sayfası
// Views/Shared/_Toasts.cshtml ile bunları bir kez toplayıp gizli veri bloğu olarak basar, wwwroot/js/toast.js gösterir.
// Sayfa kendi modelinden gelen bir sonucu (ör. bölüm kaydı hatası) göstermek isterse Add ile ekler.
public static class ToastMessages
{
    public const string Success = "success", Info = "info", Warning = "warning", Error = "error";

    // Uygulamada işlem sonucu için kullanılan bütün TempData anahtarları ve bildirim türleri.
    public static readonly IReadOnlyList<(string Key, string Type)> TempDataKeys =
    [
        ("SuccessMessage", Success),
        ("Success", Success),
        ("PlatformMessage", Success),
        ("ChannexMessage", Success),
        ("InfoMessage", Info),
        ("WarningMessage", Warning),
        ("ChannexWarning", Warning),
        ("KeptRooms", Warning),
        ("ErrorMessage", Error),
        ("Error", Error),
        ("PlatformError", Error),
        ("ChannexError", Error),
        ("SetupError", Error),
    ];

    private const string ViewDataKey = "__IvaToasts";

    public sealed record Item(string Type, string Text);

    public static void Add(ViewDataDictionary viewData, string type, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (viewData[ViewDataKey] is not List<Item> list)
        {
            list = [];
            viewData[ViewDataKey] = list;
        }
        list.Add(new Item(Normalize(type), text.Trim()));
    }

    // TempData okunduğu için istek sonunda silinir (bir kez gösterilir). Aynı tür ve metin bir kez yazılır.
    public static IReadOnlyList<Item> Collect(ITempDataDictionary tempData, ViewDataDictionary viewData)
    {
        var result = new List<Item>();
        void Push(string type, string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var item = new Item(type, text.Trim());
            if (!result.Contains(item)) result.Add(item);
        }
        foreach (var (key, type) in TempDataKeys)
            Push(type, tempData[key] as string);
        if (viewData[ViewDataKey] is List<Item> added)
            foreach (var item in added) Push(item.Type, item.Text);
        return result;
    }

    // Sayfa modeli işlem sonucunu (TempData) sayfa durumu hatasıyla birleştirdiyse (Admin/Channex) yalnız durum kısmı
    // sayfada kalır; işlem sonucu zaten bildirim olarak gösterilir. Hiçbir şey kalmazsa null.
    public static string? Remainder(string? combined, string? actionResult)
    {
        if (string.IsNullOrWhiteSpace(combined)) return null;
        if (string.IsNullOrWhiteSpace(actionResult)) return combined;
        var text = combined.Trim();
        var action = actionResult.Trim();
        if (!text.StartsWith(action, StringComparison.Ordinal)) return text;
        var rest = text[action.Length..].Trim();
        return rest.Length > 0 ? rest : null;
    }

    private static string Normalize(string? type) => type?.ToLowerInvariant() switch
    {
        "success" or "ok" => Success,
        "warning" or "warn" => Warning,
        "error" or "danger" or "err" => Error,
        _ => Info
    };
}
