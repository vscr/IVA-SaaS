using IVA.HotelManagement.Core.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using IVA.HotelManagement.Web.Platform;
using IVA.HotelManagement.Web.Infrastructure;
using System.Security.Claims;

namespace IVA.HotelManagement.Web.Tenancy;

public static class TenantWebExtensions
{
    public static IServiceCollection AddTenantAuthentication(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<TenantHostingOptions>(configuration.GetSection("Tenancy"));
        services.AddScoped<TenantRequest>();
        services.AddScoped<TenantAuthentication>();
        services.AddScoped<IUserClaimsPrincipalFactory<ApplicationUser>, TenantClaimsPrincipalFactory>();
        // Cookie validation depends on these services even when this module is registered on its own.
        services.Configure<PlatformOptions>(configuration.GetSection("Platform"));
        services.AddScoped<PlatformAuthorization>();
        services.AddScoped<PlatformMfa>();
        // Production (HTTPS) uses the hardened __Host- prefix + Secure cookie. Over the local HTTP pilot
        // that cookie is silently dropped by browsers that don't treat http://*.localhost as a secure
        // context (e.g. Firefox), which looks like "login does nothing". Set Tenancy:RequireSecureCookies
        // to false for HTTP pilots so a normal cookie (SameAsRequest) is used and login works everywhere.
        var requireSecureCookies = configuration.GetValue("Tenancy:RequireSecureCookies", true);
        // Always değil: antiforgery, Always iken proxy'siz düz HTTP isteğini (yerel yoklama, yanlış proxy ayarı) 500'e
        // çevirir. HTTPS istekte (X-Forwarded-Proto işlendikten sonra) çerez yine Secure çıkar.
        services.AddAntiforgery(options => options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
        services.AddAuthentication().AddCookie(PlatformMfa.Scheme, options =>
        {
            options.Cookie.Name = requireSecureCookies ? "__Host-IVA.Platform.Pending" : "IVA.Platform.Pending";
            options.Cookie.SecurePolicy = requireSecureCookies ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.Domain = null;
            options.Cookie.Path = "/";
            options.ExpireTimeSpan = TimeSpan.FromMinutes(5);
            options.SlidingExpiration = false;
        });
        services.Configure<SecurityStampValidatorOptions>(options => options.OnRefreshingPrincipal = context =>
        {
            if (context.CurrentPrincipal?.HasClaim(PlatformMfa.MfaClaim, PlatformMfa.MfaValue) == true
                && context.CurrentPrincipal.FindFirstValue(ClaimTypes.NameIdentifier) == context.NewPrincipal?.FindFirstValue(ClaimTypes.NameIdentifier))
                (context.NewPrincipal!.Identity as ClaimsIdentity)!.AddClaim(new Claim(PlatformMfa.MfaClaim, PlatformMfa.MfaValue));
            return Task.CompletedTask;
        });
        services.ConfigureApplicationCookie(options =>
        {
            var multiTenant = configuration.GetValue("Tenancy:EnableMultiTenantHosting", false);
            if (multiTenant && requireSecureCookies)
            {
                options.Cookie.Name = "__Host-IVA.Tenant.Identity";
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            }
            else if (multiTenant)
            {
                options.Cookie.Name = "IVA.Tenant.Identity";
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            }
            options.Cookie.Domain = null;
            options.Cookie.Path = "/";
            var identityValidator = options.Events.OnValidatePrincipal;
            options.Events.OnValidatePrincipal = async cookie =>
            {
                var request = cookie.HttpContext.RequestServices.GetRequiredService<TenantRequest>();
                var platform = multiTenant && request.IsPlatform;
                var mfa = cookie.HttpContext.RequestServices.GetRequiredService<PlatformMfa>();
                var authorization = cookie.HttpContext.RequestServices.GetRequiredService<PlatformAuthorization>();
                if (cookie.Principal == null || (platform && !authorization.IsOwner(cookie.Principal))
                    || !await mfa.ValidateSessionAsync(cookie.Principal))
                {
                    cookie.RejectPrincipal();
                    if (platform) await PlatformLoginFlow.RejectSessionAsync(cookie.HttpContext);
                    return;
                }
                if (!multiTenant) { await identityValidator(cookie); return; }
                // Platform host: standard (non-tenant-bound) Identity validation for the super admin.
                if (request.IsPlatform)
                {
                    try { await identityValidator(cookie); }
                    catch (UnauthorizedAccessException) { cookie.RejectPrincipal(); }
                    if (!authorization.IsOwner(cookie.Principal))
                    {
                        cookie.RejectPrincipal();
                        await PlatformLoginFlow.RejectSessionAsync(cookie.HttpContext);
                    }
                    return;
                }

                var tenants = cookie.HttpContext.RequestServices.GetRequiredService<TenantAuthentication>();
                // Check BEFORE security-stamp refresh can recreate claims for the requested host.
                if (!tenants.IsBoundToHost(cookie.Principal)) { cookie.RejectPrincipal(); return; }
                await tenants.ValidateAsync(cookie);
                if (cookie.Principal == null) return;
                try { await identityValidator(cookie); }
                catch (UnauthorizedAccessException) { cookie.RejectPrincipal(); return; }
                if (cookie.Principal?.Identity?.IsAuthenticated == true) await tenants.ValidateAsync(cookie);
            };
        });
        return services;
    }
}
