namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Otelin ExchangeRate-API anahtarı (docs/EXCHANGE_RATES_PLATFORM.md): otel bazlı şifreli saklanır, yalnız platform yöneticisi
/// otel detayından girer. Çağrı o anki otel bağlamında çalışır. Otel ekranları yalnız "kayıtlı mı"yı sorar; anahtarın kendisi
/// otel görünümüne ya da yanıtına hiç konmaz.
/// </summary>
public interface ITenantExchangeRateKey
{
    /// <summary>Bu otel için şifreli anahtar kaydı var mı (çözmeden; misafir kur ucu her istekte sorar).</summary>
    Task<bool> HasKeyAsync(CancellationToken ct = default);

    /// <summary>Çözülmüş anahtar; kayıt yoksa ya da okunamıyorsa null.</summary>
    Task<string?> GetApiKeyAsync(CancellationToken ct = default);
}
