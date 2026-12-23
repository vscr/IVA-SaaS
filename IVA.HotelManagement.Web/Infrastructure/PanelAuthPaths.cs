using IVA.HotelManagement.Web.Tenancy;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Infrastructure;

/// <summary>
/// Panel sign-in addresses. The hotel panel signs in under /Admin, the platform console under /Platform.
/// The old /Account/... addresses (and the old conventional /Admin/Account/...) only redirect here.
/// </summary>
public static class PanelAuthPaths
{
    public const string Login = "/Admin/Login";
    public const string Logout = "/Admin/Logout";
    public const string ChangePassword = "/Admin/ChangePassword";
    public const string AccessDenied = "/Admin/AccessDenied";
    public const string ForgotPassword = "/Admin/ForgotPassword";
    public const string ResetPassword = "/Admin/ResetPassword";
    public const string TwoFactor = "/Admin/TwoFactor";

    public const string PlatformLogin = "/Platform/Login";
    public const string PlatformLogout = "/Platform/Logout";
    public const string PlatformChangePassword = "/Platform/ChangePassword";
    public const string PlatformAccessDenied = "/Platform/AccessDenied";
    public const string PlatformTwoFactor = "/Platform/TwoFactor";
    public const string PlatformRecoveryCodes = "/Platform/RecoveryCodes";

    private static readonly string[] HotelPaths = [Login, Logout, ChangePassword, AccessDenied, ForgotPassword, ResetPassword, TwoFactor];
    private static readonly string[] PlatformPaths = [PlatformLogin, PlatformLogout, PlatformChangePassword, PlatformAccessDenied, PlatformTwoFactor, PlatformRecoveryCodes];

    // Old action name → (hotel address, platform address). null: that host has no such page.
    private static readonly Dictionary<string, (string? Hotel, string? Platform)> Legacy = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = (Login, PlatformLogin),
        ["Login"] = (Login, PlatformLogin),
        ["Logout"] = (Logout, PlatformLogout),
        ["ChangePassword"] = (ChangePassword, PlatformChangePassword),
        ["AccessDenied"] = (AccessDenied, PlatformAccessDenied),
        ["ForgotPassword"] = (ForgotPassword, null),
        ["ResetPassword"] = (ResetPassword, null),
        ["PlatformTwoFactor"] = (TwoFactor, PlatformTwoFactor),
        ["PlatformRecoveryCodes"] = (null, PlatformRecoveryCodes),
    };

    /// <summary>True on the platform (super-admin) host of a multi-tenant deployment.</summary>
    public static bool IsPlatformHost(HttpContext http) =>
        http.RequestServices.GetService<IOptions<TenantHostingOptions>>()?.Value.EnableMultiTenantHosting == true
        && http.RequestServices.GetService<TenantRequest>()?.IsPlatform == true;

    public static string LoginFor(bool platform) => platform ? PlatformLogin : Login;
    public static string AccessDeniedFor(bool platform) => platform ? PlatformAccessDenied : AccessDenied;
    public static string LogoutFor(bool platform) => platform ? PlatformLogout : Logout;
    public static string ChangePasswordFor(bool platform) => platform ? PlatformChangePassword : ChangePassword;
    public static string TwoFactorFor(bool platform) => platform ? PlatformTwoFactor : TwoFactor;

    /// <summary>Hotel sign-in pages that must stay reachable before setup is complete.</summary>
    public static bool IsHotelAuthPath(string? path) =>
        path != null && HotelPaths.Any(p => string.Equals(path.TrimEnd('/'), p, StringComparison.OrdinalIgnoreCase));

    /// <summary>Platform sign-in pages (login, logout, two-factor, ...): never a return address after sign-in.</summary>
    public static bool IsPlatformAuthPath(string? path) =>
        path != null && PlatformPaths.Any(p => string.Equals(path.TrimEnd('/'), p, StringComparison.OrdinalIgnoreCase));

    /// <summary>The new address for an old /Account/{action}; null when that page does not exist on this host.</summary>
    public static string? LegacyTarget(string? action, bool platform) =>
        Legacy.TryGetValue(action ?? "", out var target) ? (platform ? target.Platform : target.Hotel) : null;

    /// <summary>
    /// A cookie challenge address (absolute or relative) moved to the platform's own page on the platform host.
    /// Only the path changes; the scheme, host and returnUrl query stay as the cookie handler built them.
    /// </summary>
    public static string ForHost(HttpContext http, string redirectUri)
    {
        if (!IsPlatformHost(http)) return redirectUri;
        foreach (var (hotel, platform) in new[] { (Login, PlatformLogin), (AccessDenied, PlatformAccessDenied) })
        {
            var queryAt = redirectUri.IndexOf('?');
            var pathPart = queryAt < 0 ? redirectUri : redirectUri[..queryAt];
            if (pathPart.EndsWith(hotel, StringComparison.OrdinalIgnoreCase))
                return pathPart[..^hotel.Length] + platform + (queryAt < 0 ? "" : redirectUri[queryAt..]);
        }
        return redirectUri;
    }

    /// <summary>
    /// Whether a sign-in address may run on this host: the hotel's /Admin/... pages only on a hotel host, the
    /// platform's /Platform/... pages only on the platform host. Old /Account/... addresses only redirect and run on
    /// both; the old conventional /Admin/Account/... is a hotel address.
    /// </summary>
    public static bool ServedOnHost(string? path, bool platform)
    {
        var p = (path ?? "").TrimEnd('/');
        if (p.Equals("/Account", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/Account/", StringComparison.OrdinalIgnoreCase)) return true;
        if (p.Equals("/Admin/Account", StringComparison.OrdinalIgnoreCase) || p.StartsWith("/Admin/Account/", StringComparison.OrdinalIgnoreCase)) return !platform;
        return string.Equals(CanonicalFor(p, platform), p, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The address a sign-in page should be served from on this host. A hotel page asked for on the platform
    /// host (or the reverse) gets that host's own page, or null when the host has none.
    /// </summary>
    public static string? CanonicalFor(string path, bool platform)
    {
        foreach (var (hotel, plat) in Legacy.Values)
            if (string.Equals(path, hotel, StringComparison.OrdinalIgnoreCase) || string.Equals(path, plat, StringComparison.OrdinalIgnoreCase))
                return platform ? plat : hotel;
        return null;
    }
}
