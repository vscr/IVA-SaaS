using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Aynı özellikteki, adı/kodu farklı odaları bir başlık
/// altında toplar. Tip kapasite, nitelik ve fiyat <b>varsayılanlarını</b> tutar; değerler odada da
/// saklanır, çünkü fiyat motoru, müsaitlik, kilit ve Channex odadan okur. Tip değişince yalnız tip
/// değerini hâlâ taşıyan odalar güncellenir; farklı değer girilmiş oda korunur (oda değeri tipi ezer).
/// Açıklama, fotoğraf ve özellikler odaya aittir. Oda kodu, iCal ve rezervasyon tipten bağımsızdır.
/// </summary>
public class RoomType : BaseEntity
{
    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Misafir oda listesinde grupların sırası (küçük önce).</summary>
    public int SortOrder { get; set; }

    // ===== Odalara uygulanan varsayılanlar (Room'daki aynı adlı alanlar) =====
    public int Capacity { get; set; } = 2;
    public int BaseGuestCount { get; set; } = 2;
    public int MaxChildren { get; set; }
    public decimal BasePrice { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public int? AreaSqm { get; set; }
    [MaxLength(200)] public string? BedLayout { get; set; }
    [MaxLength(200)] public string? ViewDescription { get; set; }
    public bool PriceIncludesBreakfast { get; set; }

    public ICollection<Room> Rooms { get; set; } = new List<Room>();
    public ICollection<RoomTypeTranslation> Translations { get; set; } = new List<RoomTypeTranslation>();
}

public class RoomTypeTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int RoomTypeId { get; set; }
    public RoomType RoomType { get; set; } = null!;

    public int LanguageId { get; set; }
    public Language Language { get; set; } = null!;

    /// <summary>Tip adının bu dildeki karşılığı; boşsa Türkçe ad.</summary>
    [MaxLength(100)]
    public string? Name { get; set; }

    /// <summary>Odalardaki RoomTranslation.BedLayout'a uygulanır.</summary>
    [MaxLength(200)]
    public string? BedLayout { get; set; }

    /// <summary>Odalardaki RoomTranslation.ViewDescription'a uygulanır.</summary>
    [MaxLength(200)]
    public string? ViewDescription { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
