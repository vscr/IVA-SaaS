using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Http;

namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// İsteğin katalog başlığı ve birim adı (docs/GUEST_ROOM_CARDS.md §4). Kural <see cref="LodgingUnitText"/>'te; burası yalnız
/// isteğin dilini, çeviri sözlüğünü (LanguageMiddleware → HttpContext.Items) ve <c>business_type</c> ayarını toplar ve
/// sonucu istek boyunca saklar (görünüm, partial ve layout aynı nesneyi okur).
/// </summary>
public static class LodgingText
{
    private const string ItemKey = "LodgingLabels";

    public static async Task<LodgingLabels> ForRequestAsync(HttpContext http, ISiteSettingService settings)
    {
        if (http.Items[ItemKey] is LodgingLabels cached) return cached;
        var businessType = await settings.GetValueAsync(BusinessTypes.SettingKey);
        var lang = http.Items["Lang"]?.ToString() ?? "tr";
        var translations = http.Items["Translations"] as IReadOnlyDictionary<string, string>;
        var labels = LodgingUnitText.Resolve(businessType, lang, translations);
        http.Items[ItemKey] = labels;
        return labels;
    }
}
