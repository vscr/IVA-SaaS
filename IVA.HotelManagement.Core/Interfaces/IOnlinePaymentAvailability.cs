namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Bu otelin misafiri şu anda kartla ödeyebilir mi? Paket yetkisi (payment_online_enabled) tek başına yetmez; otelin
/// sağlayıcısı da açık ve ayarlı olmalıdır. Misafire veya personele ödeme sunan her yer bu kararı buradan okur.
/// </summary>
public interface IOnlinePaymentAvailability
{
    Task<bool> IsAvailableAsync();
}
