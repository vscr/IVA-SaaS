using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PwaLinkTests
{
    [Theory]
    [InlineData("/Admin")]
    [InlineData("/Admin/")]
    [InlineData("/admin/ReservationManagement/Detail/7?tab=payments#paymentHistory")]
    [InlineData("/Admin/Calendar?from=2026-10-27&name=%C3%87am%20Dere")]
    [InlineData("/Admin/Files/report.pdf?returnUrl=https%3A%2F%2Fexample.test#x")]
    [InlineData("/Admin?x=</script><script>alert(1)</script>&q=\"'")]
    public void PanelPwaPreservesSafeRootedDestinationsIncludingOpaqueQueryAndFragment(string url) => Assert.Equal(url,AdminPwaLink.Normalize(url));

    [Theory]
    [InlineData(null)][InlineData("")][InlineData("https://foreign.test/Admin")][InlineData("//foreign.test/Admin")]
    [InlineData("javascript:alert(1)")][InlineData("/Account/Logout")][InlineData("/Platform")][InlineData("/Administrator")]
    [InlineData(" /Admin")][InlineData("/Admin//foreign.test")][InlineData("/Admin\\..\\Account")]
    [InlineData("/Admin/../Account")][InlineData("/Admin/./Calendar")][InlineData("/Admin/%2e%2e/Account")]
    [InlineData("/Admin/%252e%252e/Account")][InlineData("/Admin/%2f%2fforeign.test")][InlineData("/Admin/%5cAccount")]
    [InlineData("/Admin/Bad%00Name")][InlineData("/Admin/Bad%0aName")][InlineData("/Admin/Bad%ZZName")]
    [InlineData("/Admin\r\nLocation: https://foreign.test")][InlineData("/Admin?x=\0")]
    [InlineData("/Admin/%3f%2f%2fforeign.test")][InlineData("/panel-open?u=/Admin")]
    public void PanelPwaRejectsNonPanelAndAmbiguousEncodedPaths(string? url) => Assert.Equal("/Admin",AdminPwaLink.Normalize(url));

    [Fact]
    public void PanelPwaBoundsInputAndInvalidModelFallsBackToRootWithIsolatedPagePolicy()
    {
        Assert.Equal("/Admin",AdminPwaLink.Normalize("/Admin?x="+new string('x',4096)));
        var controller=new PwaLinkController{ControllerContext=new ControllerContext{HttpContext=new DefaultHttpContext()}};
        controller.ModelState.AddModelError("u","invalid");
        var result=Assert.IsType<ViewResult>(controller.Open("/Admin/Calendar"));Assert.Equal("/Admin",result.Model);
        Assert.Equal("~/Views/Admin/PwaLink/Open.cshtml",result.ViewName);Assert.Contains("script-src 'self'",controller.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Contains("base-uri 'none'",controller.Response.Headers.ContentSecurityPolicy.ToString());Assert.Equal("DENY",controller.Response.Headers["X-Frame-Options"]);
    }
}
