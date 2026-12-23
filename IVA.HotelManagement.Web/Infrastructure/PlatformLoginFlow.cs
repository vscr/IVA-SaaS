using System;
using System.Linq;
using System.Security.Claims;
using IVA.HotelManagement.Web.Platform;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace IVA.HotelManagement.Web.Infrastructure;

// Platform giriş hedefi ve geçersiz oturum temizliği. Host kapısını çağıran kod doğrular.
public static class PlatformLoginFlow
{
    public const string Default = "/Platform";

    // Yalnız platform host'undaki ret yolları çağırır. Formun antiforgery kimliği de anonim olmalı.
    public static async Task RejectSessionAsync(HttpContext http)
    {
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        await http.SignOutAsync(PlatformMfa.Scheme);
        http.User = new ClaimsPrincipal(new ClaimsIdentity());
    }

    // The returnUrl is honored only when it is a safe local URL AND points at a platform management route
    // (/Platform or /Platform/...). Anything else — external, Home ("/"), a tenant route, or the login page
    // itself (which would loop) — falls back to /Platform.
    public static string SafeReturnUrl(string? returnUrl, Func<string, bool> isLocalUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl) || !isLocalUrl(returnUrl)) return Default;
        var path = returnUrl.Split('?', '#')[0];
        // Decode so percent-encoded traversal (%2e%2e, %2f, %5c) is inspected too.
        string decoded;
        try { decoded = Uri.UnescapeDataString(path); }
        catch (Exception) { return Default; }
        // Reject backslash paths and any "." / ".." segment (traversal that could escape /Platform).
        if (decoded.Contains('\\')) return Default;
        if (decoded.Split('/').Any(seg => seg is "." or "..")) return Default;
        // The sign-in pages now live under /Platform too; never return to them.
        if (PanelAuthPaths.IsPlatformAuthPath(decoded)) return Default;
        return string.Equals(decoded, Default, StringComparison.OrdinalIgnoreCase)
               || decoded.StartsWith(Default + "/", StringComparison.OrdinalIgnoreCase)
            ? returnUrl! : Default;
    }
}
