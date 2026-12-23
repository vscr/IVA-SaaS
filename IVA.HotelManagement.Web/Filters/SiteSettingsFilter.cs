using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace IVA.HotelManagement.Web.Filters;

public class SiteSettingsFilter : IAsyncActionFilter
{
    private readonly ISiteSettingService _settingService;

    public SiteSettingsFilter(ISiteSettingService settingService)
    {
        _settingService = settingService;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        // Admin route'larında tema inject etmiyoruz
        var isAdmin = context.RouteData.Values["area"]?.ToString() == "Admin"
                   || context.HttpContext.Request.Path.StartsWithSegments("/Admin");

        if (!isAdmin && context.Controller is Controller controller)
        {
            var settings = await _settingService.GetAllAsync();
            controller.ViewBag.SiteSettings = settings;

            // Mevcut HomeController uyumluluğu için Settings de set et
            controller.ViewBag.Settings = settings;
        }

        await next();
    }
}