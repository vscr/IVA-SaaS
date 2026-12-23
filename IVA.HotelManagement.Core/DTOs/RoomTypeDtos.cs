namespace IVA.HotelManagement.Core.DTOs;

// Oda tipi yönetim formları ve liste verileri.

public class RoomTypeListItemDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public int Capacity { get; set; }
    public decimal BasePrice { get; set; }
    public List<string> RoomLabels { get; set; } = new();
    /// <summary>Tip değerinden farklı en az bir değer taşıyan oda sayısı.</summary>
    public int DifferingRooms { get; set; }
}

public class RoomTypeEditDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public int Capacity { get; set; } = 2;
    public int BaseGuestCount { get; set; } = 2;
    public int MaxChildren { get; set; }
    public decimal BasePrice { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public int? AreaSqm { get; set; }
    public string? BedLayout { get; set; }
    public string? ViewDescription { get; set; }
    public bool PriceIncludesBreakfast { get; set; }



    /// <summary>Varsayılan dil dışındaki aktif diller.</summary>
    public List<RoomTypeTranslationInput> Translations { get; set; } = new();

    /// <summary>Bu tipe bağlı odalar (formdaki işaretli kutular).</summary>
    public List<int> RoomIds { get; set; } = new();

    /// <summary>
    /// Fiyatlar sayfası (23.11.2026): kayıtlı tipin formunda fiyat alanı yoktur. İşaretliyse gecelik fiyat, fiyata dahil kişi,
    /// ek kişi ücreti ve kahvaltı dahil tipin kayıtlı değerinden alınır (formdan gelen değer yok sayılır, boş değer fiyatı
    /// sıfırlamaz). Denetleyici formdan bağlanan değeri her istekte ezer.
    /// </summary>
    public bool KeepStoredPrices { get; set; }
}

public class RoomTypeTranslationInput
{
    public string LangCode { get; set; } = string.Empty;
    public string LangName { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? BedLayout { get; set; }
    public string? ViewDescription { get; set; }
}

/// <summary>Tip formundaki oda seçimi: odanın şu anki tipi ve tip değerinden farklı alanları.</summary>
public class RoomTypeRoomChoiceDto
{
    public int RoomId { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; }
    public int? RoomTypeId { get; set; }
    public string? RoomTypeName { get; set; }
    public List<string> DifferingFields { get; set; } = new();
}

/// <summary>Oda formundaki tip seçimi; değerler "tip değerlerini doldur" için.</summary>
public class RoomTypeOptionDto
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public int BaseGuestCount { get; set; }
    public int MaxChildren { get; set; }
    public decimal BasePrice { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public int? AreaSqm { get; set; }
    public string? BedLayout { get; set; }
    public string? ViewDescription { get; set; }
    public bool PriceIncludesBreakfast { get; set; }
}

public sealed record RoomTypeSaveResult(
    bool Success,
    string? Error,
    int? Id = null,
    int UpdatedRooms = 0,
    IReadOnlyList<string>? KeptRooms = null)
{
    public static RoomTypeSaveResult Fail(string error) => new(false, error);
}
