using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Middleware;

/// <summary>Eski misafir adreslerindeki sayısal Id'ler hedefte anlam taşımaz. Yalnız otelin GUID belirteci çözülür.</summary>
public sealed class LegacyGuestLinkMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, ApplicationDbContext db, ITenantContext tenant)
    {
        if (!HttpMethods.IsGet(http.Request.Method)) { await next(http); return; }
        var parts = (http.Request.Path.Value ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        var prefix = "";
        if (parts.Length > 0 && parts[0].ToLowerInvariant() is "tr" or "en" or "ar")
        {
            prefix = "/" + parts[0].ToLowerInvariant();
            parts = parts[1..];
        }
        string? action = null;
        string? value = null;
        if (parts.Length is 2 or 3 && parts[0].Equals("Reservation", StringComparison.OrdinalIgnoreCase))
        {
            if (parts[1].Equals("Track", StringComparison.OrdinalIgnoreCase))
            {
                if (parts.Length == 3 || http.Request.Query.ContainsKey("id"))
                {
                    action = "Track";
                    value = parts.Length == 3 ? parts[2] : http.Request.Query["id"].ToString();
                }
            }
            else if (http.Request.Query.ContainsKey("access"))
            {
                if (parts[1].Equals("Confirmation", StringComparison.OrdinalIgnoreCase)) action = "Confirmation";
                if (parts[1].Equals("ConfirmationPdf", StringComparison.OrdinalIgnoreCase)) action = "ConfirmationPdf";
                value = http.Request.Query["access"].ToString();
            }
        }
        else if (parts.Length is 2 or 3 && parts[0].Equals("Payment", StringComparison.OrdinalIgnoreCase)
                 && parts[1].Equals("Checkout", StringComparison.OrdinalIgnoreCase) && http.Request.Query.ContainsKey("access"))
        {
            // Kart sağlayıcısını çalıştırmadan onaya dön: misafir güncel ödeme seçeneklerini burada görür.
            action = "Confirmation";
            value = http.Request.Query["access"].ToString();
        }
        if (action == null) { await next(http); return; }

        GuestReservationAccess.ProtectResponse(http.Response);
        if (!tenant.IsResolved || value?.Length > 64 || !Guid.TryParse(value, out var guid) || guid == Guid.Empty)
        { await InvalidAsync(http, action, prefix, tenant.IsResolved); return; }
        var token = guid.ToString("D");
        // EF tenant filtresi korunur. URL Id'si ve extraIds hiçbir sorguya girmez.
        var id = await db.Reservations.AsNoTracking().Where(r => r.GuestAccessToken == token)
            .OrderBy(r => r.Id).Select(r => (int?)r.Id).FirstOrDefaultAsync(http.RequestAborted);
        if (id == null) { await InvalidAsync(http, action, prefix, true); return; }
        var target = action == "Track" ? "/Reservation/Track" : $"/Reservation/{action}/{id}";
        http.Response.Redirect(prefix + target + GuestAccessTokens.Query(token), permanent: false);
    }

    private async Task InvalidAsync(HttpContext http, string action, string prefix, bool resolved)
    {
        if (action != "Track" || !resolved) { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
        // Takibin mevcut geçersiz-link yanıtı sorgulama formudur. Eski belirteç/Id görünümün girdisi olmaz.
        var path = http.Request.Path;
        var query = http.Request.QueryString;
        try
        {
            // TR'nin SEO yönlendirmesi iç durum taşımamalı; geçersiz yanıt aynı istekte üretilir.
            http.Request.Path = (prefix == "/tr" ? "" : prefix) + "/Reservation/Track";
            http.Request.QueryString = QueryString.Empty;
            http.Items[GuestReservationAccess.InvalidLegacyTrackingLink] = true;
            await next(http);
        }
        finally { http.Request.Path = path; http.Request.QueryString = query; http.Items.Remove(GuestReservationAccess.InvalidLegacyTrackingLink); }
    }
}
