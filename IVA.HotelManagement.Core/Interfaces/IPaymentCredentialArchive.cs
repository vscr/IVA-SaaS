using IVA.HotelManagement.Core.Models;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Otelin önceki sağlayıcı hesapları: eski ödemenin iadesi ve doğrulaması alındığı hesapla yapılır. Sağlayıcıdan
/// bağımsızdır; her sağlayıcı kendi ayar tipini okur (<c>Iyzico@ref</c>, ileride <c>NestPay@ref</c>).
/// </summary>
public interface IPaymentCredentialArchive
{
    /// <summary>Arşivlenmiş hesap; yoksa ya da okunamıyorsa null.</summary>
    T? ReadArchived<T>(string provider, string accountRef) where T : class;
}

/// <summary>Otelin seçtiği online ödeme sağlayıcısı (<c>payment_provider</c> site ayarı; yalnız platform yazar).</summary>
public interface IPaymentProviderSelection
{
    /// <summary>Ham ayar değeri; ayar yoksa null (iyzico sayılır).</summary>
    string? ReadSelectedProvider();
}

public interface IIyzicoCredentialVerifier
{
    /// <summary>Anahtarları iyzico'ya sorar. Kabul edilirse null, edilmezse kullanıcıya gösterilecek neden döner.</summary>
    Task<string?> CheckAsync(IyzicoSettings settings, CancellationToken ct = default);
}
