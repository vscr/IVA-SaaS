namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// View'larda @inject ITranslator T ile kullanılır.
/// T["key"] şeklinde çeviri alır, T.Lang ile aktif dil kodunu döner.
/// </summary>
public interface ITranslator
{
    /// <summary>Çeviri al: T["home.hero.title"]</summary>
    string this[string key] { get; }

    /// <summary>Aktif dil kodu: "tr", "en", "ar"</summary>
    string Lang { get; }

    /// <summary>Aktif dil RTL mi?</summary>
    bool IsRtl { get; }

    /// <summary>Dilin yerel adı: "Türkçe", "English", "العربية"</summary>
    string NativeName { get; }

    /// <summary>Bayrak emoji</summary>
    string FlagIcon { get; }

    /// <summary>URL'ye dil prefix'i ekle: Url("/Room") → "/tr/Room"</summary>
    string Url(string path);
}