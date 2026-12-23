namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Channex kesinti e-postasının aşaması.</summary>
public enum ChannexOutageMailStage
{
    Down = 0,
    StillDown = 1,
    Recovered = 2
}

/// <summary>Kesinti nedeninin sade sınıfı. E-postaya ham hata metni değil yalnız bu sınıf yansır.</summary>
public enum ChannexOutageCause
{
    Other = 0,
    ApiKey = 1,
    Timeout = 2,
    Connection = 3
}

/// <summary>
/// Bildirim kuyruğu teslimatı: otelin Channex bağlantısı kesildiğinde / hâlâ kesikken / düzeldiğinde otelin kendi
/// yönetici adreslerine, otelin kendi SMTP'siyle e-posta gönderir. En az bir e-posta gönderildiyse true; koşullar
/// sağlanmadığı için (SMTP kapalı, alıcı yok, modül kapalı, bağlantı kaldırılmış, kesinti zaten bitmiş) hiçbir şey
/// gönderilmediyse false döner. Gerçek gönderim hatası istisna fırlatır; kuyruk yeniden dener.
/// </summary>
public interface IChannexOutageNotifier
{
    Task<bool> NotifyAdminsAsync(int noticeId, ChannexOutageMailStage stage, ChannexOutageCause cause, DateTime sinceUtc);
}
