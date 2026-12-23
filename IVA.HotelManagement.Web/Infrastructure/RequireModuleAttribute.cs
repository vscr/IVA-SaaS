using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Infrastructure;

public class RequireModuleAttribute : Attribute, IAsyncAuthorizationFilter
{
    private readonly string _moduleKey;

    public RequireModuleAttribute(string moduleKey)
    {
        _moduleKey = moduleKey;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var moduleService = context.HttpContext.RequestServices.GetRequiredService<IModuleService>();
        var enabled = await moduleService.IsEnabledAsync(_moduleKey);

        if (enabled) return;

        context.Result = new NotFoundResult();
    }
}
