using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>İletişim formu mesajları (Heritage). Tüm sorgular tenant filtresinden geçer.</summary>
public interface IContactMessageService
{
    /// <summary>
    /// Formu doğrular, kaydeder ve yönetici bildirimini aynı işlemde kuyruğa alır. Hata varsa kayıt
    /// yapılmaz; dönen sözlük alan adı → çeviri anahtarıdır. Bot tuzağı doluysa sessizce başarılı döner.
    /// </summary>
    Task<ContactSubmitResult> SubmitAsync(ContactMessageSubmission submission, string? language);

    /// <summary>
    /// Panel listesi, sayfalı. Okunmamışlar önce, sonra en yeni. Sayfa aralık dışındaysa en yakın
    /// geçerli sayfa döner (ör. son sayfadaki son mesaj silindiğinde bir önceki sayfa).
    /// </summary>
    Task<PagedResult<ContactMessage>> GetPageAsync(int page, int pageSize, bool unreadOnly = false);
    Task<int> CountUnreadAsync();
    Task<ContactMessage?> GetByIdAsync(int id);

    /// <summary>Üst çubuktaki mesaj kutusu: okunmamış sayısı + en yeni okunmamışlar.</summary>
    Task<ContactInboxSnapshot> GetInboxAsync(int take = 5);
    Task<bool> SetReadAsync(int id, bool isRead);
    Task<bool> DeleteAsync(int id);
}

/// <summary>Bildirim kuyruğu teslimatı: kaydedilmiş mesajı yöneticilere e-postayla bildirir.</summary>
public interface IContactMessageNotifier
{
    Task NotifyAdminsAsync(int contactMessageId);
}

public sealed class ContactMessageSubmission
{
    public string? Name { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Message { get; set; }

    /// <summary>Gizlilik/aydınlatma metni onayı.</summary>
    public bool AcceptPrivacy { get; set; }

    /// <summary>Bot tuzağı: görünmez alan; insan doldurmaz. Doluysa mesaj kaydedilmez.</summary>
    public string? Website { get; set; }
}

public sealed record ContactSubmitResult(bool Success, IReadOnlyDictionary<string, string> ErrorKeys)
{
    public static readonly ContactSubmitResult Ok = new(true, new Dictionary<string, string>());
}
