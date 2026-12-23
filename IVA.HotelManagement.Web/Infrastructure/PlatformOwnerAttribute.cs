using IVA.HotelManagement.Web.Platform;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Infrastructure;

// Restricts an action/controller to configured platform owners. Anonymous users are challenged
// (redirected to login); invalid platform sessions are cleared before showing the sign-in form.
// In multi-tenant hosting the console is served only on the platform host (other hosts get 404).
public sealed class PlatformOwnerAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var services = context.HttpContext.RequestServices;

        var hosting = services.GetRequiredService<IOptions<TenantHostingOptions>>();
        var request = services.GetRequiredService<TenantRequest>();
        if (hosting.Value.EnableMultiTenantHosting && !request.IsPlatform)
        {
            context.Result = new NotFoundResult();
            return;
        }

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            context.Result = new ChallengeResult();
            return;
        }

        if (!services.GetRequiredService<PlatformAuthorization>().IsOwner(user))
        {
            if (!request.IsPlatform) { context.Result = new NotFoundResult(); return; }
            await PlatformLoginFlow.RejectSessionAsync(context.HttpContext);
            var url = services.GetRequiredService<IUrlHelperFactory>().GetUrlHelper(context);
            var http = context.HttpContext.Request;
            var target = PlatformLoginFlow.SafeReturnUrl(http.PathBase + http.Path + http.QueryString, url.IsLocalUrl);
            context.Result = new RedirectResult(PanelAuthPaths.PlatformLogin + "?ReturnUrl=" + Uri.EscapeDataString(target));
        }
    }
}
