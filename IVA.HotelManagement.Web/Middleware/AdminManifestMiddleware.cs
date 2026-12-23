using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Tenancy;

namespace IVA.HotelManagement.Web.Middleware;

// The public installation metadata uses only the resolved hotel's display name.
// Run before static files so the shipped template can never shadow this response.
public sealed class AdminManifestMiddleware
{
    private readonly RequestDelegate next;
    private readonly Lazy<JsonObject> template;

    public AdminManifestMiddleware(RequestDelegate next, IWebHostEnvironment environment)
    {
        this.next = next;
        template = new(() =>
        {
            using var stream = environment.WebRootFileProvider.GetFileInfo("admin.webmanifest").CreateReadStream();
            return JsonNode.Parse(stream)!.AsObject();
        });
    }

    public async Task InvokeAsync(HttpContext http)
    {
        if (!string.Equals(http.Request.Path.Value, "/admin.webmanifest", StringComparison.OrdinalIgnoreCase))
        { await next(http); return; }
        var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved) { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            http.Response.Headers.Allow = "GET, HEAD";
            return;
        }

        var settings = http.RequestServices.GetRequiredService<ISiteSettingService>();
        var request = http.RequestServices.GetRequiredService<TenantRequest>();
        var brand = SiteBranding.NameOrProduct(await settings.GetAllAsync(), request.Tenant?.Name);
        // Clone all nested values per request; no tenant name is written to the shared template.
        var manifest = template.Value.DeepClone().AsObject();
        manifest["name"] = brand + " Admin";
        manifest["short_name"] = brand + " Admin";
        manifest["description"] = brand + " yönetim paneli";
        foreach (var screenshot in manifest["screenshots"]!.AsArray())
            screenshot!["label"] = brand + " Yönetim Paneli";

        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        http.Response.ContentType = "application/manifest+json; charset=utf-8";
        http.Response.ContentLength = bytes.Length;
        // No public asset marker: the browser/CDN/Cloudflare response policy remains no-store.
        if (!HttpMethods.IsHead(http.Request.Method)) await http.Response.Body.WriteAsync(bytes, http.RequestAborted);
    }
}
