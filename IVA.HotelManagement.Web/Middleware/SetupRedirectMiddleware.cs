using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Middleware;

public class SetupRedirectMiddleware
{
    private readonly RequestDelegate _next;

    public SetupRedirectMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? string.Empty;

        // Platform host (süper-admin konsolu) tenant-scoped değildir; otel kurulum
        // kontrolüne tabi değil — aksi hâlde /Platform/Login → /Setup'a düşer.
        var tenantRequest = context.RequestServices.GetService<TenantRequest>();
        if (tenantRequest?.IsPlatform == true)
        {
            await _next(context);
            return;
        }

        var tenantHosting = context.RequestServices
            .GetService<IOptions<TenantHostingOptions>>()?.Value.EnableMultiTenantHosting == true;

        if (tenantHosting)
        {
            // Multi-tenant flow: the Owner is provisioned on the platform and signs in first, then runs
            // Setup. Login/Setup/coming-soon/static must stay reachable while setup is pending; the panel
            // funnels to Setup; the public front-end shows "hazırlanıyor" until setup completes.
            if (IsAlwaysReachable(path))
            {
                await _next(context);
                return;
            }

            var (completed, published) = await ReadPublicationAsync(context);
            var panelPath = IsPanelPath(path);

            // Kurulum bitti: panel açık. Misafir sitesi yalnız sahip yayınladıysa ya da yayın anahtarı hiç yazılmamışsa
            // (kurulumu eski sihirbazla bitmiş oteller) açıktır (SitePublication).
            if (completed && (panelPath || SitePublication.IsPublicOpen("true", published)))
            {
                await _next(context);
                return;
            }

            if (!completed && panelPath)
                context.Response.Redirect("/Setup");
            else
                context.Response.Redirect("/Hazirlaniyor"); // public front-end kapalı
            return;
        }

        // Single-tenant: unchanged first-run behavior.
        if (!ShouldCheckSetup(path))
        {
            await _next(context);
            return;
        }

        var setupCompleted = await IsSetupCompletedAsync(context);
        if (!setupCompleted)
        {
            context.Response.Redirect("/Setup");
            return;
        }

        await _next(context);
    }

    // Paths that must work even before a tenant completes setup (multi-tenant mode).
    private static bool IsAlwaysReachable(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return path.Equals("/health", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/health/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Setup", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/Account", StringComparison.OrdinalIgnoreCase) // old addresses: they only redirect
            || IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.IsHotelAuthPath(path)
            || path.StartsWith("/Hazirlaniyor", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/lib", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/css", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/js", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/images", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/uploads", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase);
    }

    // Panel ve panelin kullandığı yollar: site yayında değilken de açıktır.
    private static bool IsPanelPath(string path) =>
        path.StartsWith("/Admin", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/panel-open", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/media", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/admin.webmanifest", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/sw-admin.js", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/Error", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/Error/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/Home/Error", StringComparison.OrdinalIgnoreCase);

    private static async Task<(bool SetupCompleted, string? Published)> ReadPublicationAsync(HttpContext context)
    {
        try
        {
            var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
            var values = await db.SiteSettings
                .AsNoTracking()
                .Where(s => s.Key == SitePublication.SetupCompletedKey || s.Key == SitePublication.PublishedKey)
                .Select(s => new { s.Key, s.Value })
                .ToListAsync();
            return (SitePublication.IsTrue(values.FirstOrDefault(v => v.Key == SitePublication.SetupCompletedKey)?.Value),
                values.FirstOrDefault(v => v.Key == SitePublication.PublishedKey)?.Value);
        }
        catch
        {
            // IsSetupCompletedAsync ile aynı: tabloya erişilemezse uygulamayı döngüye sokma.
            return (true, null);
        }
    }

    private static bool ShouldCheckSetup(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.StartsWith("/Setup", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/lib", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/css", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/js", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/images", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/uploads", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase)) return false;
        // Sign-in pages moved under /Admin keep their old rule: only the login page itself funnels to Setup.
        if (IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.IsHotelAuthPath(path))
            return path.TrimEnd('/').Equals(IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.Login, StringComparison.OrdinalIgnoreCase);

        return path.StartsWith("/Admin", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/panel-open", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/Account/Login", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/Account", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> IsSetupCompletedAsync(HttpContext context)
    {
        try
        {
            var db = context.RequestServices.GetRequiredService<ApplicationDbContext>();
            var value = await db.SiteSettings
                .AsNoTracking()
                .Where(s => s.Key == "setup_completed")
                .Select(s => s.Value)
                .FirstOrDefaultAsync();

            return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // Migration/seed sırasında tabloya erişilemezse uygulamayı döngüye sokma.
            // Program.cs başlangıçta migration + seed çalıştırdığı için normal akışta buraya düşülmez.
            return true;
        }
    }
}
