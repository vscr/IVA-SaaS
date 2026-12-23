namespace IVA.HotelManagement.Web.Platform;

/// <summary>
/// Platform (süper-admin) sahipleri. Deployment yapılandırmasında tanımlanır; otel yöneticileri
/// platform sahibi değildir. Değerler e-posta, kullanıcı adı veya Identity kullanıcı kimliği olabilir.
/// Kaynak: config bölümü "Platform" (ör. env `Platform__Owners__0`).
/// </summary>
public sealed class PlatformOptions
{
    public List<string> Owners { get; set; } = new();

    /// <summary>
    /// Süper-admin platform konsolunun sunulacağı host(lar) (ör. panel.iva.com / lokalde admin.localhost).
    /// Boşsa platform host ayrımı devre dışıdır (konsol mevcut davranışla çalışır). Doluysa: bu host'lar
    /// tenant çözümlemesini bypass eder ve yalnız platform konsolunu sunar; /Platform yalnız burada açılır.
    /// </summary>
    public List<string> Hosts { get; set; } = new();

    public bool IsPlatformHost(string? host) => !string.IsNullOrWhiteSpace(host)
        && Hosts.Any(h => !string.IsNullOrWhiteSpace(h) && string.Equals(h.Trim(), host, StringComparison.OrdinalIgnoreCase));
}
