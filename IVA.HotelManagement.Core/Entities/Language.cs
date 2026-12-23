namespace IVA.HotelManagement.Core.Entities;

public class Language
{
    public int Id { get; set; }

    /// <summary>ISO 639-1 kod: "tr", "en", "ar"</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Dil adı (admin için): "Türkçe", "English", "العربية"</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Dilin kendi adı (müşteri için): "Türkçe", "English", "العربية"</summary>
    public string NativeName { get; set; } = string.Empty;

    /// <summary>Bayrak ikonu veya emoji: "🇹🇷", "🇬🇧", "🇸🇦"</summary>
    public string FlagIcon { get; set; } = string.Empty;

    /// <summary>Sağdan sola yazım (Arapça vb.)</summary>
    public bool IsRtl { get; set; }

    /// <summary>Varsayılan dil mi?</summary>
    public bool IsDefault { get; set; }

    /// <summary>Aktif mi?</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Sıralama</summary>
    public int DisplayOrder { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public ICollection<Translation> Translations { get; set; } = new List<Translation>();
}