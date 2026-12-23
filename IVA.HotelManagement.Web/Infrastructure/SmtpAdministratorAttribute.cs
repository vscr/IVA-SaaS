using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Infrastructure;

// TenantAuthentication projects only current Owner/Administrator memberships to Admin.
// A settings permission (including a legacy Manager profile) never grants SMTP access.
public sealed class SmtpAdministratorAttribute : Attribute, IAuthorizationFilter
{
    public static bool CanManage(System.Security.Claims.ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && user.IsInRole("Admin");

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        if (!CanManage(context.HttpContext.User)) context.Result = new StatusCodeResult(403);
    }
}
