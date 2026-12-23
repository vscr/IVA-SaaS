using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Infrastructure;

public class RequirePermissionAttribute : Attribute, IAsyncAuthorizationFilter
{
    private readonly string[] _permissionKeys;

    // Any of the keys grants access (e.g. a narrow Staff permission next to the broader Manager one).
    public RequirePermissionAttribute(params string[] permissionKeys)
    {
        _permissionKeys = permissionKeys;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var user = context.HttpContext.User;

        // Giriş yapılmamış
        if (!user.Identity?.IsAuthenticated ?? true)
        {
            context.Result = new RedirectResult(PanelAuthPaths.Login);
            return;
        }

        // Admin her şeye erişebilir
        if (user.IsInRole("Admin"))
            return;

        // Manager permission kontrolü
        if (user.IsInRole("Manager"))
        {
            var permissionService = context.HttpContext.RequestServices
                .GetRequiredService<IPermissionService>();

            foreach (var key in _permissionKeys)
                if (await permissionService.HasPermissionAsync("Manager", key))
                    return;
        }

        // Tenant Staff: fixed least-privilege set, never the Admin role (see StaffAccess).
        if (user.IsInRole(StaffAccess.Role) && _permissionKeys.Any(StaffAccess.Permissions.Contains))
            return;

        // Yetkisiz
        context.Result = new RedirectResult(PanelAuthPaths.AccessDenied);
    }
}