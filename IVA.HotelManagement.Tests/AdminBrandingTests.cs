extern alias WebHost;

using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.Extensions.FileProviders;
using Xunit;
using Manifest = WebHost::IVA.HotelManagement.Web.Middleware.AdminManifestMiddleware;

namespace IVA.HotelManagement.Tests;

public class AdminBrandingTests
{
    [Theory]
    [InlineData("Site", "Legal", "Tenant", "Site")]
    [InlineData(" ", " Legal ", "Tenant", "Legal")]
    [InlineData("Hotel Management", "Legal", "Tenant", "Legal")]
    [InlineData(" hotel MANAGEMENT ", "", " Tenant ", "Tenant")]
    [InlineData(null, null, "Tenant", "Tenant")]
    [InlineData(null, null, null, "IVA")]
    [InlineData(" ", " ", " ", "IVA")]
    [InlineData("0", "Legal", "Tenant", "0")]
    [InlineData(" Çınar فندق ", "Legal", "Tenant", "Çınar فندق")]
    [InlineData("<script>name</script>", "Legal", "Tenant", "<script>name</script>")]
    public void PanelBrandUsesSiteCompanyTenantProductPrecedence(string? site, string? company, string? tenant, string expected)
    {
        Assert.Equal(expected, SiteBranding.NameOrProduct(new Dictionary<string, string?>
        { [SiteBranding.NameKey] = site, [SiteBranding.CompanyTitleKey] = company }, tenant));
    }

    [Fact]
    public void SidebarSplitPreservesTheCompleteHotelNameAndHandlesSingleWord()
    {
        Assert.Equal(("Çınar", "Dağ Oteli"), SiteBranding.SplitForDisplay(" Çınar  Dağ Oteli "));
        Assert.Equal(("IVA", ""), SiteBranding.SplitForDisplay("IVA"));
    }

    [Fact]
    public async Task NonManifestRequestsNeedNeitherTenantServicesNorTemplateFile()
    {
        var called = false; var middleware = new Manifest(_ => { called = true; return Task.CompletedTask; }, new EmptyEnvironment());
        var http = new DefaultHttpContext(); http.Request.Path = "/css/admin.css";
        await middleware.InvokeAsync(http); Assert.True(called);
    }

    [Theory]
    [InlineData(false, "GET", 404)]
    [InlineData(false, "HEAD", 404)]
    [InlineData(true, "POST", 405)]
    public async Task MissingTenantAndUnsafeMethodNeverReadSettingsOrStaticTemplate(bool resolved, string method, int status)
    {
        using var services = new ServiceCollection().AddSingleton<ITenantContext>(new StubTenant(resolved)).BuildServiceProvider();
        var middleware = new Manifest(_ => throw new InvalidOperationException("Must not fall through to static files"), new EmptyEnvironment());
        var http = new DefaultHttpContext { RequestServices = services }; http.Request.Path = "/admin.webmanifest"; http.Request.Method = method;
        await middleware.InvokeAsync(http); Assert.Equal(status, http.Response.StatusCode);
        if (status == 405) Assert.Equal("GET, HEAD", http.Response.Headers.Allow);
    }

    private sealed class StubTenant(bool resolved) : ITenantContext
    {
        public bool IsResolved => resolved;
        public TenantIdentity Tenant => new(Guid.NewGuid(), "synthetic", "Synthetic");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    private sealed class EmptyEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Synthetic";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
