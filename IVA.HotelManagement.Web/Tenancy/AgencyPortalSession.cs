using System.Security.Claims;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;

namespace IVA.HotelManagement.Web.Tenancy;

// Separate protected ticket: legacy phone-only ISession values are never accepted.
public static class AgencyPortalSession
{
    private static readonly object ForeignHotelTicket = new();
    public const string Scheme = "AgencyPortal";
    public const string TenantClaim = "iva:agency_tenant";
    public const string AgencyClaim = "iva:agency_id";
    public const string StampClaim = "iva:agency_stamp";

    public static ClaimsPrincipal Principal(Guid tenant, AgencyUserDto user) => new(new ClaimsIdentity([
        new Claim(TenantClaim, tenant.ToString("D")), new Claim(AgencyClaim, user.AgencyId.ToString()),
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.Name),
        new Claim(ClaimTypes.MobilePhone, user.Phone), new Claim(StampClaim, user.SecurityStamp)
    ], Scheme));

    public static int? ResolveAgencyId(ClaimsPrincipal principal, Guid tenant)
    {
        if (principal.Identity?.AuthenticationType != Scheme || !principal.Identity.IsAuthenticated
            || principal.FindAll(TenantClaim).Count() != 1 || principal.FindFirstValue(TenantClaim) != tenant.ToString("D")
            || principal.FindAll(AgencyClaim).Count() != 1 || principal.FindAll(ClaimTypes.NameIdentifier).Count() != 1
            || principal.FindAll(StampClaim).Count() != 1 || string.IsNullOrEmpty(principal.FindFirstValue(StampClaim))) return null;
        return int.TryParse(principal.FindFirstValue(AgencyClaim), out var id) && id > 0 ? id : null;
    }

    public static IServiceCollection AddAgencyPortalAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication().AddCookie(Scheme, options =>
        {
            options.Cookie.Name = ".HotelManagement.AgencyAuth";
            options.Cookie.Path = "/Agency";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = configuration.GetValue("Tenancy:RequireSecureCookies", true)
                ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromHours(8);
            options.SlidingExpiration = false;
            options.Events.OnValidatePrincipal = async cookie =>
            {
                var tenant = cookie.HttpContext.RequestServices.GetRequiredService<ITenantContext>();
                if (tenant.IsResolved && Guid.TryParse(cookie.Principal?.FindFirstValue(TenantClaim), out var ticketTenant)
                    && ticketTenant != tenant.Tenant.Id)
                    cookie.HttpContext.Items[ForeignHotelTicket] = true;
                var agency = tenant.IsResolved && cookie.Principal != null ? ResolveAgencyId(cookie.Principal, tenant.Tenant.Id) : null;
                var user = agency != null && int.TryParse(cookie.Principal!.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)
                    ? await cookie.HttpContext.RequestServices.GetRequiredService<IAgencyService>()
                        .ValidateSessionAsync(agency.Value, userId, cookie.Principal!.FindFirstValue(StampClaim)!) : null;
                if (user == null) { cookie.RejectPrincipal(); return; }
                cookie.ReplacePrincipal(Principal(tenant.Tenant.Id, user));
            };
            options.Events.OnRedirectToLogin = context =>
            {
                var path = context.Request.Path;
                var search = path.StartsWithSegments("/Agency/Search", StringComparison.OrdinalIgnoreCase);
                if (context.HttpContext.Items.ContainsKey(ForeignHotelTicket)
                    && (search || path.StartsWithSegments("/Agency/Statement", StringComparison.OrdinalIgnoreCase)))
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                else if (search || path.StartsWithSegments("/Agency/RoomDetail")
                    || path.StartsWithSegments("/Agency/CalendarData")
                    || path.StartsWithSegments("/Agency/CalculatePrice")) context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else context.Response.Redirect("/Agency/Login");
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        return services;
    }
}
