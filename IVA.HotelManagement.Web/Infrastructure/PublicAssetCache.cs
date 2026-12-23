namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>Only the file-serving code may opt a response into shared caching.</summary>
public static class PublicAssetCache
{
    private static readonly object Key = new();

    public static void Mark(HttpContext context, bool immutable = false) =>
        context.Items[Key] = immutable ? "public,max-age=31536000,immutable" : "public,max-age=3600";

    public static void Apply(HttpContext context)
    {
        var response = context.Response;
        var type = response.ContentType?.Split(';')[0].Trim().ToLowerInvariant() ?? "";
        var assetType = type.StartsWith("image/") || type.StartsWith("font/")
            || type.StartsWith("audio/") || type.StartsWith("video/")
            || type is "text/css" or "text/javascript" or "application/javascript"
                or "application/font-woff" or "application/vnd.ms-fontobject" or "application/manifest+json";
        var allowed = (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
            && response.StatusCode is 200 or 206 or 304
            && assetType && !response.Headers.ContainsKey("Set-Cookie")
            && context.Items.ContainsKey(Key);
        var policy = allowed ? (string)context.Items[Key]! : "no-store";
        response.Headers.CacheControl = policy;
        response.Headers["CDN-Cache-Control"] = policy;
        response.Headers["Cloudflare-CDN-Cache-Control"] = policy;
        if (!allowed)
        {
            response.Headers.Pragma = "no-cache";
            response.Headers.Expires = "0";
        }
    }
}
