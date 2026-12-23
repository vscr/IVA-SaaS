using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("disabled")]
    [InlineData("inactive")]
    public Task R1A01WorkerPrecheckCannotAuthorizeRunAfterPlatformChange(string mutation) => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        var scopes = new R1A09WorkerScopes(provider);
        var dispatcher = new TenantJobDispatcher(scopes, provider.GetRequiredService<IConfiguration>(),
            NullLogger<TenantJobDispatcher>.Instance);
        using var worker = new ChannexWorker(dispatcher, NullLogger<ChannexWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await scopes.BeforeRuntime.Task.WaitAsync(TimeSpan.FromSeconds(20)); // real worker precheck was true; Run has not acquired Channex lock
            await R1A01PlatformChangeAsync(provider, mutation);
            var before = await R1BusinessSnapshotAsync(provider);
            handler.Requests.Clear(); // exclude T2's remote webhook close from T1's HTTP count
            scopes.Release.Set();
            await scopes.GuardCompleted.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(1, scopes.GuardCalls);
            Assert.Empty(handler.Requests);
            Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
        }
        finally { scopes.Release.Set(); await worker.StopAsync(default); }
    });

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("disabled")]
    [InlineData("inactive")]
    public Task R1A01ManualModulePrecheckCannotAuthorizeRunAfterPlatformChange(string mutation) => WithPostgresAsync(async (provider, handler, _) =>
    {
        await SeedAsync(provider);
        await using var stale = await TenantScopeAsync(provider);
        var services = stale.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        var modules = new ModuleService(new SiteSettingService(db));
        using var filterServices = new ServiceCollection().AddSingleton<IVA.HotelManagement.Core.Interfaces.IModuleService>(modules)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = filterServices };
        var filter = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
        await new RequireModuleAttribute(ModuleKeys.ChannelChannex).OnAuthorizationAsync(filter);
        Assert.Null(filter.Result); // actual manual authorization filter accepted the old grant
        var controller = Controller(services); // captures old scoped options before T2 commit

        await R1A01PlatformChangeAsync(provider, mutation);
        var before = await R1BusinessSnapshotAsync(provider);
        handler.Requests.Clear();
        await controller.Run(default);
        Assert.NotNull(controller.TempData["ChannexError"]);
        Assert.Null(controller.TempData["ChannexMessage"]);
        Assert.Empty(handler.Requests);
        Assert.Equal(before, await R1BusinessSnapshotAsync(provider));
    });

    private static async Task R1A01PlatformChangeAsync(ServiceProvider provider, string mutation)
    {
        if (mutation == "inactive")
        {
            await using var platform = provider.CreateAsyncScope();
            await platform.ServiceProvider.GetRequiredService<TenantCatalogService>().SetActiveAsync(TenantId, false);
        }
        else
            await provider.GetRequiredService<ChannexActivationService>().DisableAsync(TenantId);
    }
}
