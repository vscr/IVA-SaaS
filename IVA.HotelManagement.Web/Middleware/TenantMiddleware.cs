using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace IVA.HotelManagement.Web.Middleware;

public sealed class TenantHostMiddleware(RequestDelegate next)
{
    private const string UnavailablePage = """
        <!doctype html>
        <html lang="tr">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <title>Site erişime kapalı</title>
          <style>
            body { margin: 0; padding: 16vh 1.5rem 2rem; font: 1rem/1.5 system-ui, sans-serif; }
            main { max-width: 36rem; margin: auto; }
            h1 { font-size: clamp(1.5rem, 5vw, 2rem); }
          </style>
        </head>
        <body>
          <main><h1>Bu site şu anda erişime kapalı.</h1></main>
        </body>
        </html>
        """;

    private static readonly PathString[] NonPagePrefixes =
        ["/api", "/health", "/media", "/uploads", "/css", "/js", "/lib", "/images"];

    public async Task InvokeAsync(HttpContext http, IOptions<TenantHostingOptions> options, TenantCatalogService catalog,
        TenantRequest request, IOptions<Platform.PlatformOptions> platform)
    {
        if (options.Value.EnableMultiTenantHosting)
        {
            // The super-admin platform host bypasses tenant resolution and serves only the console.
            if (platform.Value.IsPlatformHost(http.Request.Host.Host))
            {
                request.MarkPlatform();

                // Root → console. The app home routes through the tenant-scoped layout
                // (SettingService/translations) which has no tenant on the platform host.
                var path = http.Request.Path.Value;
                if (string.IsNullOrEmpty(path) || path == "/")
                {
                    http.Response.Redirect("/Platform");
                    return;
                }

                await next(http);
                return;
            }

            // Hata işleyici aynı isteği /Home/Error için yeniden çalıştırır; otel o istekte zaten çözüldü ve host
            // değişmez. Yeniden atamak hata sayfası yerine ikinci bir istisna ve çıplak 500 üretiyordu.
            if (request.Tenant != null) { await next(http); return; }

            // No custom tenant header, suffix matching, or X-Forwarded-Host trust.
            var tenant = await catalog.ResolveHostAsync(http.Request.Host.Host, http.RequestAborted);
            if (tenant == null)
            {
                http.Response.StatusCode = StatusCodes.Status404NotFound;
                if (IsHtmlNavigation(http.Request)
                    && await catalog.IsVerifiedInactiveHostAsync(http.Request.Host.Host, http.RequestAborted))
                {
                    http.Response.ContentType = "text/html; charset=utf-8";
                    if (!HttpMethods.IsHead(http.Request.Method))
                        await http.Response.WriteAsync(UnavailablePage, http.RequestAborted);
                }
                return;
            }
            request.Resolve(tenant);
        }
        await next(http);
    }

    private static bool IsHtmlNavigation(HttpRequest request)
    {
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            || Path.HasExtension(request.Path.Value)
            || NonPagePrefixes.Any(prefix => request.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)))
            return false;

        var mode = request.Headers["Sec-Fetch-Mode"];
        return (mode.Count == 0 || string.Equals(mode.ToString(), "navigate", StringComparison.OrdinalIgnoreCase))
            && request.GetTypedHeaders().Accept.Any(value => value.Quality is not 0
                && string.Equals(value.MediaType.Value, "text/html", StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class TenantScopeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, IOptions<TenantHostingOptions> options, TenantAccessService access,
        ITenantContext tenant, TenantRequest request)
    {
        // Platform host: no tenant scope (the console works on the global catalog). An already resolved scope is
        // the same request re-executed by the exception handler; its user was projected on the first pass.
        if (options.Value.EnableMultiTenantHosting && !request.IsPlatform && !tenant.IsResolved)
        {
            try
            {
                if (http.User.Identity?.IsAuthenticated == true)
                {
                    var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (userId == null) { http.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
                    await access.InitializeUserAsync(http.Request.Host.Host, userId, http.RequestAborted);
                    http.User = TenantAuthentication.Project(http.User, tenant.Tenant.Id, tenant.Role!.Value);
                }
                else await access.InitializePublicAsync(http.Request.Host.Host, http.RequestAborted);
            }
            catch (UnauthorizedAccessException) { http.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        }
        await next(http);
    }
}

// Global administration and the legacy session-based agency portal need their own tenant conversion.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class UnavailableInTenantHostingAttribute : Attribute;

public sealed class TenantEndpointBoundaryMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, IOptions<TenantHostingOptions> options, TenantRequest request)
    {
        if (options.Value.EnableMultiTenantHosting && http.GetEndpoint()?.Metadata.GetMetadata<UnavailableInTenantHostingAttribute>() != null)
        { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        // Sign-in addresses belong to one panel: /Admin/... only on a hotel host, /Platform/... only on the
        // platform host (old /Account/... addresses only redirect). Checked before authorization so the other
        // panel's address is simply not found, never a sign-in challenge.
        if (options.Value.EnableMultiTenantHosting
            && http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType() == typeof(AccountController)
            && !IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.ServedOnHost(http.Request.Path.Value, request.IsPlatform))
        { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        // A hotel host never opens the platform console, not even as a sign-in challenge (PlatformOwner would
        // also refuse it, but only after authorization has already asked an anonymous visitor to sign in).
        if (options.Value.EnableMultiTenantHosting && !request.IsPlatform
            && http.Request.Path.StartsWithSegments("/Platform", StringComparison.OrdinalIgnoreCase))
        { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        if (options.Value.EnableMultiTenantHosting && request.IsPlatform)
        {
            // Static files have already been served. Only the platform console, account actions and
            // health endpoint can run without a hotel scope; guest/admin actions need a tenant.
            var controller = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>()?.ControllerTypeInfo.AsType();
            // Exact shipped controller only. Keep this boundary closed to other controllers,
            // including unauthenticated endpoints or plugins with a matching type name.
            var recoveryConsole = controller?.FullName == "IVA.HotelManagement.Web.Controllers.PlatformRecoveryController"
                && controller.Assembly == typeof(PlatformController).Assembly;
            if (controller != typeof(PlatformController) && controller != typeof(PlatformChannelSupportController)
                && controller != typeof(PlatformSubscriptionController)
                && controller != typeof(PlatformBillingController) && controller != typeof(AccountController)
                && controller != typeof(PlatformLeadsController)
                && controller != typeof(PlatformReleasesController)
                && controller != typeof(IVA.HotelManagement.Web.Controllers.Api.PlatformLeadIntakeController)
                && !recoveryConsole
                && !string.Equals(http.Request.Path.Value, "/health", StringComparison.OrdinalIgnoreCase))
            { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        }
        await next(http);
    }
}
