using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Web.Helpers;

/// <summary>
/// Veritabanındaki UTC anı otelin saat diliminde gösterir. <c>ToLocalTime()</c> sunucunun dilimini kullanır;
/// üretim sunucusu UTC çalıştığından ekrana otel saati yerine UTC basılırdı.
/// </summary>
public static class HotelClock
{
    public static DateTime Local(HttpContext context, DateTime utc)
    {
        var tenant = context.RequestServices?.GetService<ITenantContext>();
        var zone = TenantTimeZone.Resolve(tenant?.IsResolved == true ? tenant.Tenant.TimeZoneId : null);
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
    }

    /// <summary>Otelin bugünü. <c>DateTime.Today</c> UTC sunucuda 00:00-03:00 arası bir önceki günü verir.</summary>
    public static DateTime Today(HttpContext context) => Local(context, DateTime.UtcNow).Date;
}
