namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Kart ödeme oturumunun ömrü. Sağlayıcının ödeme formu 30 dakika geçerlidir; bu sürede tamamlanmayan "Pending" deneme
/// terk edilmiş sayılır. Kayıt "Pending" kalır: geç gelen gerçek sağlayıcı bildirimi yine doğrulanıp işlenir ya da
/// incelemeye (ReviewRequired) alınır. Panel bu denemeyi "Süresi doldu" olarak gösterir.
/// </summary>
public static class CardPaymentSession
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public static bool IsAbandoned(string? status, DateTime createdAtUtc, DateTime utcNow)
        => status == "Pending" && utcNow - createdAtUtc >= Lifetime;
}
