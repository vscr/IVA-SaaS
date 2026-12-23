namespace IVA.HotelManagement.Core.Constants;

/// <summary>
/// Online ödeme sağlayıcıları (Sanal POS tasarımı §3–§4, 16.11.2026). Bir otelde aynı anda tek sağlayıcı açıktır; seçim
/// otelin <see cref="SettingKey"/> site ayarındadır ve yalnız platform yazar. Ayar yoksa iyzico sayılır (bugünkü oteller).
/// </summary>
public static class PaymentProviders
{
    public const string SettingKey = "payment_provider";

    /// <summary>Ayar değerleri (küçük harf).</summary>
    public const string Iyzico = "iyzico";
    public const string NestPay = "nestpay";

    /// <summary>Ödeme kaydına (<c>Payments.Provider</c>) ve şifreli bölüm adına yazılan adlar.</summary>
    public const string IyzicoName = "Iyzico";
    public const string NestPayName = "NestPay";

    /// <summary>NestPay hesap parmak izinin öneki (banka + mağaza no + ortam). iyzico parmak izi öneksizdir.</summary>
    public const string NestPayAccountPrefix = "np:";

    /// <summary>Platformun seçebildiği sağlayıcılar; NestPay ilk aşamada yalnız test ortamında çalışır.</summary>
    public static readonly IReadOnlyList<string> Selectable = [Iyzico, NestPay];

    /// <summary>Ayar değerini çözer: boş ya da tanınmayan değer iyzico değildir, olduğu gibi döner (fabrika kapalı tutar).</summary>
    public static string Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? Iyzico : value.Trim().ToLowerInvariant();

    /// <summary>Sağlayıcı adı (<c>Iyzico</c>, <c>NestPay</c>) ya da ayar değeri için ayar değeri.</summary>
    public static string? FromName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        Iyzico => Iyzico,
        NestPay => NestPay,
        _ => null
    };

    /// <summary>Hesap parmak izinin ait olduğu sağlayıcı (ayar değeri).</summary>
    public static string FromAccountRef(string accountRef) =>
        accountRef.StartsWith(NestPayAccountPrefix, StringComparison.Ordinal) ? NestPay : Iyzico;

    /// <summary>Şifreli bölüm ve ödeme kaydı adı.</summary>
    public static string Name(string provider) => provider switch
    {
        NestPay => NestPayName,
        _ => IyzicoName
    };

    /// <summary>Otel sahibinin gördüğü ad.</summary>
    public static string DisplayName(string provider) => provider switch
    {
        NestPay => "NestPay",
        _ => "iyzico"
    };
}
