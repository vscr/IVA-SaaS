namespace IVA.HotelManagement.Core.Entities;

public class Translation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    /// <summary>Hangi dile ait</summary>
    public int LanguageId { get; set; }

    /// <summary>
    /// Çeviri anahtarı: "home.hero.title", "rooms.detail.capacity", "common.book_now"
    /// Format: section.subsection.key
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Çeviri değeri: "Hotel Management'e Hoş Geldiniz"</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// Bölüm/Grup: "home", "rooms", "reservation", "common", "footer", "navigation"
    /// Filtreleme ve toplu düzenleme için
    /// </summary>
    public string Section { get; set; } = string.Empty;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Navigation
    public Language Language { get; set; } = null!;
}