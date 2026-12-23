using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantModuleTests
{
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }

    [Fact]
    public async Task PlatformGrantsAreIsolatedAndLegacySettingsCannotOverrideThem()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var platform = new ApplicationDbContext(options);
        var catalog = new TenantCatalogService(platform);
        var a = await catalog.CreateAsync("a", "A");
        var b = await catalog.CreateAsync("b", "B");
        await using var dbA = new ApplicationDbContext(options, new Context(a.Id));
        await using var dbB = new ApplicationDbContext(options, new Context(b.Id));
        var settingsA = new SiteSettingService(dbA);
        var settingsB = new SiteSettingService(dbB);
        var modules = new ModuleService(settingsA);
        foreach (var setting in ModuleKeys.SettingKeys.Values)
            dbA.SiteSettings.Add(new SiteSetting { Key = setting, Value = "true" });
        await dbA.SaveChangesAsync();
        foreach (var premium in TenantPackages.PremiumModules) Assert.False(await modules.IsEnabledAsync(premium));
        foreach (var setting in ModuleKeys.SettingKeys.Values)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => settingsA.SetValueAsync(setting.ToUpperInvariant(), "true"));

        await catalog.SetModulesAsync(a.Id, "  Pro  ", [ModuleKeys.IcalSync, ModuleKeys.OnlinePayment]);
        Assert.Equal("Pro", a.PackageName);
        Assert.True(await modules.IsEnabledAsync(ModuleKeys.IcalSync));
        Assert.Equal("true", (await settingsA.GetAllAsync())["payment_online_enabled"]);
        Assert.Equal("false", await settingsB.GetValueAsync("payment_online_enabled"));
        await settingsA.SetValueAsync("ical_sync_enabled", "true"); // Operational settings remain tenant-owned.
        Assert.Equal("true", await settingsA.GetValueAsync("ical_sync_enabled"));

        using var services = new ServiceCollection().AddSingleton<IModuleService>(modules).BuildServiceProvider();
        AuthorizationFilterContext Request() => new(new ActionContext(new DefaultHttpContext { RequestServices = services },
            new RouteData(), new ActionDescriptor()), []);
        var allowed = Request();
        await new RequireModuleAttribute(ModuleKeys.OnlinePayment).OnAuthorizationAsync(allowed);
        Assert.Null(allowed.Result);
        await catalog.SetModulesAsync(a.Id, "Basic", []);
        var denied = Request();
        await new RequireModuleAttribute(ModuleKeys.OnlinePayment).OnAuthorizationAsync(denied);
        Assert.IsType<NotFoundResult>(denied.Result);
        Assert.False(await modules.IsEnabledAsync(ModuleKeys.OnlinePayment));
        var after = await settingsA.GetAllAsync();
        foreach (var premium in TenantPackages.PremiumModules) Assert.Equal("false", after[ModuleKeys.SettingKeys[premium]]);
        foreach (var included in TenantPackages.IncludedModules) Assert.Equal("true", after[ModuleKeys.SettingKeys[included]]);
    }

    [Fact]
    public async Task InvalidCatalogChangesDoNotOverwriteExistingGrants()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options);
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("draft", "Draft");
        await catalog.SetModulesAsync(tenant.Id, "Pro", ["AGENCY", "agency"]);
        Assert.Equal("[\"agency\"]", tenant.AllowedModulesJson);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetModulesAsync(tenant.Id, "Invalid", ["unknown"]));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetModulesAsync(tenant.Id, new string('x', 101), []));
        Assert.Equal("Pro", tenant.PackageName);
        Assert.Equal("[\"agency\"]", tenant.AllowedModulesJson);
        var states = await new ModuleService(new SiteSettingService(db)).GetModuleStatesAsync();
        foreach (var premium in TenantPackages.PremiumModules) Assert.False(states[premium]);
        Assert.Empty(ModuleKeys.ReadAllowed("invalid json"));
        Assert.Empty(ModuleKeys.ReadAllowed("[1]"));
        Assert.Empty(ModuleKeys.ReadAllowed("[\"channel_browser_import\"]"));
        Assert.DoesNotContain("channel_browser_import", ModuleKeys.Labels.Keys);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetModulesAsync(tenant.Id, "Pro", ["channel_browser_import"]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new SiteSettingService(db)
            .SetValueAsync("module_channel_channex_enabled", "true"));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ModuleManagementRequiresPlatformOwnerOnPlatformHost(bool owner, bool platformHost, bool allowed)
    {
        var request = new IVA.HotelManagement.Web.Tenancy.TenantRequest();
        if (platformHost) request.MarkPlatform();
        var collection = new ServiceCollection()
            .Configure<IVA.HotelManagement.Web.Tenancy.TenantHostingOptions>(o => o.EnableMultiTenantHosting = true)
            .Configure<IVA.HotelManagement.Web.Platform.PlatformOptions>(o => o.Owners = ["platform@example.test"])
            .AddSingleton(request).AddSingleton<IVA.HotelManagement.Web.Platform.PlatformAuthorization>();
        collection.AddLogging();
        collection.AddDataProtection().UseEphemeralDataProtectionProvider();
        collection.AddAuthentication()
            .AddCookie(Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme)
            .AddCookie(IVA.HotelManagement.Web.Platform.PlatformMfa.Scheme);
        collection.AddMvcCore();
        using var services = collection.BuildServiceProvider();
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity([
            new("amr", "mfa"),
            new(System.Security.Claims.ClaimTypes.Email, owner ? "platform@example.test" : "hotel@example.test"),
            new(System.Security.Claims.ClaimTypes.Role, "Manager")], "test"));
        var context = new AuthorizationFilterContext(new ActionContext(new DefaultHttpContext { RequestServices = services, User = user },
            new RouteData(), new ActionDescriptor()), []);
        await new PlatformOwnerAttribute().OnAuthorizationAsync(context);
        if (allowed) Assert.Null(context.Result);
        else if (platformHost)
        {
            var redirect = Assert.IsType<RedirectResult>(context.Result);
            Assert.StartsWith("/Platform/Login?ReturnUrl=", redirect.Url);
            Assert.False(context.HttpContext.User.Identity?.IsAuthenticated);
            Assert.Equal(2, context.HttpContext.Response.Headers.SetCookie.Count);
        }
        else
        {
            Assert.IsType<NotFoundResult>(context.Result);
            Assert.False(context.HttpContext.Response.Headers.ContainsKey("Set-Cookie"));
            Assert.True(context.HttpContext.User.Identity?.IsAuthenticated);
        }
        var controller = typeof(IVA.HotelManagement.Web.Controllers.PlatformController);
        Assert.True(Attribute.IsDefined(controller, typeof(PlatformOwnerAttribute)));
        Assert.True(Attribute.IsDefined(controller.GetMethod("SetModules")!, typeof(ValidateAntiForgeryTokenAttribute)));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSqlMigrationPreservesOldRightsAndNewTenantsStartWithoutModules()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(
            $"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = new ApplicationDbContext(options);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        try
        {
            var migrations = (await db.Database.GetPendingMigrationsAsync()).ToArray();
            var previous = migrations[Array.FindIndex(migrations, m => m.EndsWith("_AddPlatformModuleEntitlements")) - 1];
            await db.GetService<IMigrator>().MigrateAsync(previous);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tenants" ("Id", "Slug", "Name", "IsActive", "CreatedAt", "TimeZoneId")
                VALUES ({a}, 'a', 'A', true, now(), 'Europe/Istanbul'), ({b}, 'b', 'B', false, now(), 'Europe/Istanbul');
                INSERT INTO "SiteSettings" ("TenantId", "Key", "Value", "UpdatedAt") VALUES
                ({a}, 'module_extra_services_enabled', 'false', now()),
                ({a}, 'module_agency_enabled', 'YES', now()),
                ({a}, 'payment_online_enabled', '1', now()),
                ({a}, 'module_pdf_confirmation_enabled', E'\t', now()),
                ({b}, 'module_channel_channex_enabled', 'on', now());
                """);
            await db.Database.MigrateAsync();
            var first = await db.Tenants.SingleAsync(t => t.Id == a);
            var second = await db.Tenants.SingleAsync(t => t.Id == b);
            Assert.Equal(new[] { "agency", "online_payment", "pdf_confirmation" }, ModuleKeys.ReadAllowed(first.AllowedModulesJson).Order());
            Assert.Equal(new[] { "channel_channex", "extra_services", "pdf_confirmation" }, ModuleKeys.ReadAllowed(second.AllowedModulesJson).Order());
            var catalog = new TenantCatalogService(db);
            var created = await catalog.CreateAsync("new", "New");
            Assert.Empty(ModuleKeys.ReadAllowed(created.AllowedModulesJson));

            // The generic module form cannot grant Channex — that is reserved for the single activation control.
            await catalog.SetModulesAsync(created.Id, "Pro", [ModuleKeys.ExtraServices, ModuleKeys.ChannelChannex]);
            db.ChangeTracker.Clear();
            var afterGeneric = await db.Tenants.SingleAsync(t => t.Id == created.Id);
            Assert.Equal("Pro", afterGeneric.PackageName);
            Assert.Contains(ModuleKeys.ExtraServices, ModuleKeys.ReadAllowed(afterGeneric.AllowedModulesJson));
            Assert.DoesNotContain(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(afterGeneric.AllowedModulesJson));

            // Once the activation control has granted Channex, the generic form preserves it even when the
            // submitted list omits it (so no direct registration path bypasses the activation flow).
            afterGeneric.AllowedModulesJson = System.Text.Json.JsonSerializer.Serialize(new[] { ModuleKeys.ExtraServices, ModuleKeys.ChannelChannex });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await catalog.SetModulesAsync(created.Id, "Pro", [ModuleKeys.Agency]);
            db.ChangeTracker.Clear();
            var preserved = ModuleKeys.ReadAllowed((await db.Tenants.SingleAsync(t => t.Id == created.Id)).AllowedModulesJson);
            Assert.Contains(ModuleKeys.ChannelChannex, preserved);      // preserved despite being omitted
            Assert.Contains(ModuleKeys.Agency, preserved);
            Assert.DoesNotContain(ModuleKeys.ExtraServices, preserved); // other modules are still replaced
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
