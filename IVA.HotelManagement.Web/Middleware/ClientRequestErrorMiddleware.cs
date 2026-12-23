namespace IVA.HotelManagement.Web.Middleware;

// Kestrel'in reddettiği istek (gövde sınırı, okunamayan gövde, gövde zaman aşımı) istemcinin hatasıdır: durum kodu
// istemciye döner, hata işleyiciye ve err kaydına gitmez. Yoksa girişsiz biri tek istekle yerel alarm üretebiliyordu
// (Prova Channex testi, 03.11.2026: 16 KB üstü webhook üç err kaydı bıraktı).
public sealed class ClientRequestErrorMiddleware(RequestDelegate next, ILogger<ClientRequestErrorMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try { await next(http); }
        catch (BadHttpRequestException ex) when (!http.Response.HasStarted)
        {
            // Yol ve sorgu değil, yalnız uç adı: misafir yolu kod veya belirteç taşıyabilir.
            logger.LogInformation("Client request rejected: {StatusCode} {Method} {Endpoint}",
                ex.StatusCode, http.Request.Method, http.GetEndpoint()?.DisplayName ?? "none");
            http.Response.Clear();
            http.Response.StatusCode = ex.StatusCode;
        }
    }
}
