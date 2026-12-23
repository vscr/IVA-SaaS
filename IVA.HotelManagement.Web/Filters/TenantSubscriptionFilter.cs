using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace IVA.HotelManagement.Web.Filters;

// Controller metadata, rather than URL prefixes: Calendar's /UpdateIcalUrls is a panel write too.
public sealed class TenantSubscriptionFilter(TenantSubscriptionService subscriptions, ITenantContext tenant,
    IOptions<TenantHostingOptions> hosting, TenantRequest request) : IAsyncResourceFilter, IOrderedFilter
{
    public int Order => -1000;
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var controller = (context.ActionDescriptor as ControllerActionDescriptor)?.ControllerTypeInfo;
        var panel = controller?.Namespace == "IVA.HotelManagement.Web.Controllers.Admin"
            || controller?.AsType() == typeof(Controllers.SetupController);
        if (!hosting.Value.EnableMultiTenantHosting || request.IsPlatform || !tenant.IsResolved || !panel
            || http.User.Identity?.IsAuthenticated != true)
        { await next(); return; }
        var method = http.Request.Method;
        var writes = !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method);
        await using var lease = writes ? await subscriptions.AcquirePanelWriteLeaseAsync(tenant.Tenant.Id, http.RequestAborted) : null;
        var status = await subscriptions.GetStatusAsync(tenant.Tenant.Id, http.RequestAborted);
        http.Items[typeof(SubscriptionStatus)] = status;
        if (writes && status.IsReadOnly)
        {
            const string suffix = " Misafir sitesi, mevcut rezervasyonlar, ödeme callback'leri ve arka plan işleri çalışmaya devam eder.";
            if (http.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
                context.Result = new ViewResult { ViewName = "~/Views/Shared/SubscriptionReadOnly.cshtml", StatusCode = 403,
                    ViewData = new Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary<SubscriptionStatus>(
                        new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), context.ModelState) { Model = status } };
            else
                context.Result = new JsonResult(new { success = false, code = "subscription_read_only",
                    message = status.Message + suffix, error = status.Message + suffix }) { StatusCode = 403 };
            http.Response.Headers.CacheControl = "no-store";
            return;
        }
        await next();
    }
}
