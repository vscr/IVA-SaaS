using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Sitedeki iletişim formundan gelen mesaj (Heritage). Panelde "Misafir Mesajları" sayfasında
/// listelenir; yöneticiye e-posta ile de bildirilir (bildirim kuyruğu). Kişisel veri içerir
/// (ad, e-posta, telefon): yalnızca gereken alanlar tutulur, IP saklanmaz.
/// </summary>
public class ContactMessage : BaseEntity
{
    public const int NameMax = 100;
    public const int EmailMax = 150;
    public const int PhoneMax = 30;
    public const int MessageMax = 2000;

    [MaxLength(NameMax)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(EmailMax)]
    public string Email { get; set; } = string.Empty;

    [MaxLength(PhoneMax)]
    public string? Phone { get; set; }

    [MaxLength(MessageMax)]
    public string Message { get; set; } = string.Empty;

    /// <summary>Formun gönderildiği site dili (tr/en/ar) — yanıt dilini seçmek için.</summary>
    [MaxLength(5)]
    public string? Language { get; set; }

    public bool IsRead { get; set; }
}
