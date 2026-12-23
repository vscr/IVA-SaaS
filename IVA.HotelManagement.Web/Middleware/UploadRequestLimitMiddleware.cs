using IVA.HotelManagement.Web.Infrastructure;

namespace IVA.HotelManagement.Web.Middleware;

public sealed class UploadRequestLimitMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (Limit(context.Request) is not { } limit) { await next(context); return; }
        var (maximum, message) = limit;
        if (context.Request.ContentLength > maximum)
        { await RejectAsync(context, message); return; }
        try { await next(context); }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413 && !context.Response.HasStarted)
        { context.Response.Clear(); await RejectAsync(context, message); }
    }

    private static (long Maximum, string Message)? Limit(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method)) return null;
        var path = request.Path;
        if (SettingsAction(path, "UploadHeroSlides")
            || path.Equals(new PathString("/Admin/RoomManagement/UploadImages"), StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/Admin/PageManagement/UploadImage", StringComparison.OrdinalIgnoreCase))
            return (UploadLimits.MaximumRequestBytes, UploadLimits.BatchTooLargeMessage);
        if (SettingsAction(path, "UploadBrandImage") || SettingsAction(path, "UploadAboutImage"))
            return (UploadLimits.SingleImageRequestBytes, UploadLimits.SingleImageTooLargeMessage);
        return null;
    }

    // Site Ayarları yüklemeleri eski adreste (/Admin/SiteSettings/…) ve 07.11.2026'dan beri bölüm adresinde
    // (/Admin/Branding/…, AdminMenu.SettingsRoute) gelir; ikisinde de aynı sınır geçerli.
    private static bool SettingsAction(PathString path, string action)
    {
        var parts = (path.Value ?? "").Trim('/').Split('/');
        return parts.Length == 3
            && string.Equals(parts[0], "Admin", StringComparison.OrdinalIgnoreCase)
            && string.Equals(parts[2], action, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(parts[1], "SiteSettings", StringComparison.OrdinalIgnoreCase)
                || AdminMenu.SettingsSections.Any(s => string.Equals(s.Path, parts[1], StringComparison.OrdinalIgnoreCase)));
    }

    private static Task RejectAsync(HttpContext context, string message)
    {
        context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message, context.RequestAborted);
    }
}
