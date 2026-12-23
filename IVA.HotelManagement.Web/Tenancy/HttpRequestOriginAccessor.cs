using IVA.HotelManagement.Core.Interfaces;

namespace IVA.HotelManagement.Web.Tenancy;

/// <summary>
/// TenantSiteAddress için o anki isteğin adresi. İstek dışında (kuyruk/iCal/Channex işleri) null.
/// Platform konsolu isteği hiçbir otele bağlanmaz: başka bir otelin adresi yerine konsol host'u asla kullanılmaz.
/// </summary>
public sealed class HttpRequestOriginAccessor(IHttpContextAccessor accessor) : IRequestOriginAccessor
{
    public RequestOrigin? Current
    {
        get
        {
            var http = accessor.HttpContext;
            if (http == null || !http.Request.Host.HasValue) return null;
            var services = http.RequestServices;
            var platform = services?.GetService<TenantRequest>()?.IsPlatform == true;
            var tenant = services?.GetService<ITenantContext>();
            Guid? tenantId = !platform && tenant is { IsResolved: true } ? tenant.Tenant.Id : null;
            return new RequestOrigin(http.Request.Scheme, http.Request.Host.Host, http.Request.Host.Port, tenantId);
        }
    }
}

public static class TenantSiteAddressRequestExtensions
{
    /// <summary>
    /// İstek içinde mutlak kök: platformdaki otel adresi; o yoksa (tek kiracılı kurulum/çözülmemiş otel) bu isteğin adresi.
    /// </summary>
    public static async Task<string> BaseUrlOrRequestAsync(this ITenantSiteAddress? address, HttpRequest request)
        => (address == null ? null : await address.GetBaseUrlAsync(request.HttpContext.RequestAborted))
           ?? $"{request.Scheme}://{request.Host}".TrimEnd('/');
}
