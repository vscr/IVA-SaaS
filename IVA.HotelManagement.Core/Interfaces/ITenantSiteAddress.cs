namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Otelin dışarıya verilen mutlak adresi: e-posta, PDF, iCal bildirimi, canonical, sitemap ve robots bağlantıları.
/// Tek kaynak, platformda otel için tanımlı doğrulanmış adrestir (TenantDomains); otel yöneticisi bu adresi değiştiremez
/// (eski <c>site_base_url</c> ayarı 16.11.2026'dan beri okunmaz). Kural: docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi".
/// </summary>
public interface ITenantSiteAddress
{
    /// <summary>
    /// "https://prova.ivapms.com" biçiminde, sonda "/" olmadan. Güvenli bir adres yoksa null döner; çağıran o zaman
    /// mutlak bağlantı üretmez (e-postada düğme basılmaz). Asla örnek/yer tutucu adres döndürmez.
    /// </summary>
    Task<string?> GetBaseUrlAsync(CancellationToken ct = default);
}

/// <summary>O anki HTTP isteğinin adresi; arka plan işlerinde (kuyruk, iCal, Channex) null.</summary>
/// <param name="TenantId">İsteğin bağlı olduğu otel; platform konsolu ya da çözülmemiş istekte null.</param>
public sealed record RequestOrigin(string Scheme, string Host, int? Port, Guid? TenantId);

public interface IRequestOriginAccessor
{
    RequestOrigin? Current { get; }
}
