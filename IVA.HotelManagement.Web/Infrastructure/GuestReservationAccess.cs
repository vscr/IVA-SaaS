using System.Security.Claims;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Who may open a guest reservation page (confirmation, PDF, online payment): the holder of the reservation's
/// guest token, or a staff session that may open the same reservation in the admin panel. A numeric id alone
/// never grants access and there is no token-less fallback.
/// </summary>
public static class GuestReservationAccess
{
    // Yalnız aynı istek içindeki eski Track çözümlemesinin durumudur; URL'ye taşınmaz.
    internal static readonly object InvalidLegacyTrackingLink = new();

    public static bool CanView(ClaimsPrincipal user, string? storedToken, string? providedToken) =>
        IsStaffSession(user) || GuestAccessTokens.Matches(storedToken, providedToken);

    // Mirrors who may open reservations in ReservationManagementController (Admin, Manager, tenant Staff with
    // reservations.view — see StaffAccess). In tenant mode the
    // membership role is re-validated on every request, so these roles are scoped to the current hotel.
    public static bool IsStaffSession(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && (user.IsInRole("Admin") || user.IsInRole("Manager") || user.IsInRole("Staff"));

    // Token pages must not leak the secret through Referer (CDN assets, wa.me links) or shared caches.
    // Same value antiforgery writes for pages with a form: "no-store" alone made it log a Warning on every render.
    public static void ProtectResponse(HttpResponse response)
    {
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.CacheControl = "no-cache, no-store";
        response.Headers.Pragma = "no-cache";
    }
}
