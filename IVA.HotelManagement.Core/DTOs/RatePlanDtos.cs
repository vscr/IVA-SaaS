using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

// Heritage: fiyat planı yönetimi (panel) ve misafire sunulan plan listesi.
public class RatePlanDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal AdjustmentPercent { get; set; }
    public bool NonRefundable { get; set; }
    public bool IsActive { get; set; }   // formda işaretsiz kutu gönderilmez → false (varsayılan true olsaydı pasife alınamazdı)
    public int SortOrder { get; set; }
    /// <summary>Kanal yöneticisinde (Channex → OTA) ek fiyat planı olarak sat. Formda işaretsiz kutu gönderilmez → false.</summary>
    public bool SellOnChannels { get; set; }
    /// <summary>Pansiyon tipi; boş = Standart'la aynı.</summary>
    public BoardType? BoardType { get; set; }
    public string? IncludesNote { get; set; }
    /// <summary>Yalnız panel gösterimi: kaydı engellemeyen uyarılar.</summary>
    public List<string> Warnings { get; set; } = new();
    public List<RatePlanTranslationInput> Translations { get; set; } = new();
}

public class RatePlanTranslationInput
{
    public string LangCode { get; set; } = string.Empty;
    public string LangName { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? IncludesNote { get; set; }
}

/// <summary>Aktif plan. <see cref="DisplayName"/> istek dilinde (çevrilmemişse pansiyon adı ya da genel etiket); <see cref="Name"/>
/// varsayılan dilde (panel/kayıt). <see cref="Board"/> boş = Standart'la aynı; <see cref="IncludesNote"/> istek dilinde.</summary>
public sealed record ActiveRatePlan(int Id, string Name, string DisplayName, decimal AdjustmentPercent, bool NonRefundable,
    BoardType? Board = null, string? IncludesNote = null);
