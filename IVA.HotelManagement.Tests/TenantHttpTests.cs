using System.Security.Claims;
using System.Reflection;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Middleware;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantHttpTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [Theory]
    [InlineData(typeof(IVA.HotelManagement.Web.Controllers.Admin.DashboardController), "/Admin/Dashboard", 404)]
    [InlineData(typeof(IVA.HotelManagement.Web.Controllers.ReservationController), "/Reservation/Create", 404)]
    [InlineData(typeof(IVA.HotelManagement.Web.Controllers.PlatformController), "/Platform", 200)]
    [InlineData(typeof(AccountController), "/Platform/Login", 200)]
    [InlineData(typeof(AccountController), "/Account/Login", 200)]
    [InlineData(typeof(AccountController), "/Platform/TwoFactor", 200)]
    [InlineData(typeof(AccountController), "/Platform/RecoveryCodes", 200)]
    [InlineData(typeof(AccountController), "/Admin/Login", 404)] // the hotel's sign-in address never opens on the platform host
    [InlineData(typeof(AccountController), "/Admin/TwoFactor", 404)]
    [InlineData(typeof(AccountController), "/Admin/Account/Login", 404)]
    public async Task PlatformHostOnlyRunsPlatformAndAccountActions(Type controllerType, string path, int expectedStatus)
    {
        var request = new TenantRequest();
        request.MarkPlatform();
        var http = new DefaultHttpContext();
        http.Request.Path = path;
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new ControllerActionDescriptor { ControllerTypeInfo = controllerType.GetTypeInfo() }),
            "test"));
        var reached = false;
        var middleware = new TenantEndpointBoundaryMiddleware(_ => { reached = true; return Task.CompletedTask; });

        await middleware.InvokeAsync(http, Options.Create(new TenantHostingOptions { EnableMultiTenantHosting = true }), request);

        Assert.Equal(expectedStatus, http.Response.StatusCode);
        Assert.Equal(expectedStatus == 200, reached);
    }

    [Fact]
    public async Task PlatformHostAllowsHealthEndpoint()
    {
        var request = new TenantRequest();
        request.MarkPlatform();
        var http = new DefaultHttpContext();
        http.Request.Path = "/health";
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, EndpointMetadataCollection.Empty, "health"));
        var reached = false;
        var middleware = new TenantEndpointBoundaryMiddleware(_ => { reached = true; return Task.CompletedTask; });

        await middleware.InvokeAsync(http, Options.Create(new TenantHostingOptions { EnableMultiTenantHosting = true }), request);

        Assert.True(reached);
    }

    [Fact]
    public async Task SingleHotelModePreservesExistingIdentityLogin()
    {
        await using var host = await Harness.CreateAsync(tenantHosting: false);
        var login = await host.SendAsync("legacy.example.com", login: true);
        Assert.Equal(302, login.Response.StatusCode);
        var cookie = login.Response.Headers.SetCookie.Single()!.Split(';')[0];
        var result = await host.SendAsync("legacy.example.com", cookie);
        Assert.Equal(200, result.Response.StatusCode);
        Assert.Equal(SingleTenantCompatibility.TenantId, result.Items["tenant"]);
    }

    [Fact]
    public async Task UnknownHostCannotUseTenantOrForwardedHeadersAsFallback()
    {
        await using var host = await Harness.CreateAsync();
        var response = await host.SendAsync("unknown.example.com", publicEndpoint: true, forwardedHost: "a.example.com");
        Assert.Equal(404, response.Response.StatusCode);
        Assert.False(response.Items.ContainsKey("handlerReached"));
        var known = await host.SendAsync("a.example.com", publicEndpoint: true, forwardedHost: "b.example.com");
        Assert.Equal(A, known.Items["tenant"]);
    }

    [Fact]
    public async Task RealLoginCookieWorksOnlyForItsHotelEvenWithMembershipInBoth()
    {
        await using var host = await Harness.CreateAsync();
        var login = await host.SendAsync("a.example.com", login: true);
        Assert.Equal(302, login.Response.StatusCode);
        var cookie = login.Response.Headers.SetCookie.Single()!.Split(';')[0];
        Assert.StartsWith("__Host-IVA.Tenant.Identity=", cookie);
        Assert.DoesNotContain("domain=", login.Response.Headers.SetCookie.ToString(), StringComparison.OrdinalIgnoreCase);
        var own = await host.SendAsync("a.example.com", cookie);
        Assert.Equal(200, own.Response.StatusCode);
        Assert.Equal(A, own.Items["tenant"]);
        Assert.Equal(401, (await host.SendAsync("b.example.com", cookie)).Response.StatusCode);
    }

    [Fact]
    public async Task GlobalAdminCookieCannotGrantAdminToStaffMembership()
    {
        await using var host = await Harness.CreateAsync();
        var cookie = host.Cookie(B); // A signed cookie contains the old/global Admin role.
        Assert.Equal(403, (await host.SendAsync("b.example.com", cookie)).Response.StatusCode);
        var publicView = await host.SendAsync("b.example.com", cookie, publicEndpoint: true);
        Assert.False((bool)publicView.Items["admin"]!);
        Assert.True((bool)publicView.Items["staff"]!);
        Assert.Equal(401, (await host.SendAsync("a.example.com", host.Cookie(null))).Response.StatusCode);
    }

    [Fact]
    public async Task MembershipRevocationAndRoleChangeApplyToExistingCookie()
    {
        await using var host = await Harness.CreateAsync();
        var cookie = host.Cookie(A);
        Assert.Equal(200, (await host.SendAsync("a.example.com", cookie)).Response.StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.TenantMemberships.SingleAsync(m => m.TenantId == A)).Role = TenantRole.Staff;
            await db.SaveChangesAsync();
        }
        Assert.Equal(401, (await host.SendAsync("a.example.com", cookie)).Response.StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.TenantMemberships.SingleAsync(m => m.TenantId == A)).IsActive = false;
            await db.SaveChangesAsync();
        }
        Assert.Equal(401, (await host.SendAsync("a.example.com", cookie)).Response.StatusCode);
        var deniedLogin = await host.SendAsync("a.example.com", login: true);
        Assert.Equal(400, deniedLogin.Response.StatusCode);
        Assert.Equal(0, deniedLogin.Response.Headers.SetCookie.Count);
    }

    [Fact]
    public async Task IdentitySecurityStampValidationStillRevokesCookie()
    {
        await using var host = await Harness.CreateAsync();
        var cookie = host.Cookie(A);
        using (var scope = host.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            await users.UpdateSecurityStampAsync((await users.FindByIdAsync("user"))!);
        }
        Assert.Equal(401, (await host.SendAsync("a.example.com", cookie)).Response.StatusCode);
    }

    [Fact]
    public async Task SuspendedTenantAndGlobalEndpointsAreNotReachable()
    {
        await using var host = await Harness.CreateAsync();
        Assert.Equal(404, (await host.SendAsync("a.example.com", host.Cookie(A), blocked: true)).Response.StatusCode);
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == A)).IsActive = false;
            await db.SaveChangesAsync();
        }
        Assert.Equal(404, (await host.SendAsync("a.example.com", host.Cookie(A))).Response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/", "text/html,application/xhtml+xml,*/*;q=0.8", "navigate", true)]
    [InlineData("GET", "/Admin/Login", "text/html", null, true)]
    [InlineData("HEAD", "/", "text/html", null, true)]
    [InlineData("GET", "/api/test", "text/html", "navigate", false)]
    [InlineData("GET", "/uploads/test", "text/html", "navigate", false)]
    [InlineData("GET", "/admin.webmanifest", "text/html", "navigate", false)]
    [InlineData("GET", "/", "text/html;q=0,*/*", "navigate", false)]
    [InlineData("GET", "/", "text/html", "cors", false)]
    [InlineData("GET", "/", "application/json", null, false)]
    [InlineData("POST", "/Reservation/PaymentCallback", "text/html", "navigate", false)]
    public async Task SuspendedHostServesHtmlOnlyForBrowserPages(
        string method, string path, string accept, string? fetchMode, bool expectsHtml)
    {
        await using var host = await Harness.CreateAsync();
        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetActiveAsync(A, false);

        var response = await host.SendAsync("a.example.com", host.Cookie(A), path: path, method: method, accept: accept, fetchMode: fetchMode);

        Assert.Equal(404, response.Response.StatusCode);
        Assert.False(response.Items.ContainsKey("handlerReached"));
        Assert.False(response.Response.Headers.ContainsKey("Content-Disposition"));
        Assert.Equal(expectsHtml ? "text/html; charset=utf-8" : null, response.Response.ContentType);
        var body = System.Text.Encoding.UTF8.GetString(((MemoryStream)response.Response.Body).ToArray());
        if (expectsHtml && method == "GET")
            Assert.Contains("Bu site şu anda erişime kapalı.", body);
        else
            Assert.Empty(body);
    }

    [Fact]
    public async Task UnverifiedAndUnknownHostsKeepEmpty404ForBrowserPages()
    {
        await using var host = await Harness.CreateAsync();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == A)).IsActive = false;
            (await db.TenantDomains.SingleAsync(d => d.Host == "a.example.com")).VerifiedAt = null;
            await db.SaveChangesAsync();
        }

        foreach (var domain in new[] { "a.example.com", "unknown.example.com" })
        {
            var response = await host.SendAsync(domain, path: "/", accept: "text/html", fetchMode: "navigate");
            Assert.Equal(404, response.Response.StatusCode);
            Assert.Null(response.Response.ContentType);
            Assert.Equal(0, response.Response.Body.Length);
            Assert.False(response.Items.ContainsKey("handlerReached"));
        }
    }

    private sealed class Harness(ServiceProvider services) : IAsyncDisposable
    {
        public ServiceProvider Services => services;
        private const string Password = "Tenant-Test-123!";

        public static async Task<Harness> CreateAsync(bool tenantHosting = true)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddRouting();
            services.AddControllersWithViews();
            services.AddAuthorization();
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            services.AddScoped<TenantContext>(_ => tenantHosting ? new TenantContext() : SingleTenantCompatibility.CreateContext());
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
            services.AddScoped(sp => new ApplicationDbContext(options, sp.GetRequiredService<ITenantContext>()));
            services.AddScoped<TenantCatalogService>();
            services.AddScoped<TenantAccessService>();
            services.AddIdentity<ApplicationUser, IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
            services.AddTenantAuthentication(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Tenancy:EnableMultiTenantHosting"] = tenantHosting.ToString() }).Build());
            // Login eylemi belirteci kendi doğrular; bu düzenek eylemi doğrudan çağırır (red yolu: NewCustomerRehearsalFindingsTests).
            services.AddSingleton(NotificationDeliveryTests.Stub.For<Microsoft.AspNetCore.Antiforgery.IAntiforgery>(_ => Task.FromResult(true)));
            services.ConfigureApplicationCookie(o =>
            {
                o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
            });
            var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = new ApplicationUser { Id = "user", UserName = "user@example.com", NormalizedUserName = "USER@EXAMPLE.COM",
                Email = "user@example.com", NormalizedEmail = "USER@EXAMPLE.COM", SecurityStamp = "original-stamp" };
            user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, Password);
            db.Users.Add(user);
            db.Roles.Add(new IdentityRole { Id = "admin-role", Name = "Admin", NormalizedName = "ADMIN" });
            db.UserRoles.Add(new IdentityUserRole<string> { RoleId = "admin-role", UserId = user.Id });
            db.Tenants.AddRange(
                new Tenant { Id = A, Name = "A", Slug = "a", IsActive = true, Domains = [new TenantDomain { Host = "a.example.com", VerifiedAt = DateTime.UtcNow }] },
                new Tenant { Id = B, Name = "B", Slug = "b", IsActive = true, Domains = [new TenantDomain { Host = "b.example.com", VerifiedAt = DateTime.UtcNow }] });
            db.TenantMemberships.AddRange(new TenantMembership { TenantId = A, UserId = user.Id, Role = TenantRole.Administrator },
                new TenantMembership { TenantId = B, UserId = user.Id, Role = TenantRole.Staff });
            await db.SaveChangesAsync();
            return new Harness(provider);
        }

        public string Cookie(Guid? tenant)
        {
            var options = services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "user"), new(ClaimTypes.Name, "user@example.com"),
                new(ClaimTypes.Role, "Admin"), new("AspNet.Identity.SecurityStamp", "original-stamp") };
            if (tenant != null)
            {
                claims.Add(new(TenantAuthentication.TenantClaim, tenant.Value.ToString("D")));
                claims.Add(new(TenantAuthentication.RoleClaim, ((int)(tenant == A ? TenantRole.Administrator : TenantRole.Staff)).ToString()));
            }
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, IdentityConstants.ApplicationScheme));
            return options.Cookie.Name + "=" + options.TicketDataFormat.Protect(new AuthenticationTicket(principal,
                new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, IdentityConstants.ApplicationScheme));
        }

        public async Task<DefaultHttpContext> SendAsync(string domain, string? cookie = null, bool publicEndpoint = false,
            string? forwardedHost = null, bool login = false, bool blocked = false, string? path = null,
            string method = "GET", string? accept = null, string? fetchMode = null)
        {
            using var scope = services.CreateScope();
            var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            http.Request.Scheme = "https";
            http.Request.Host = new HostString(domain);
            http.Request.Path = path ?? (login ? "/Admin/Login" : "/Admin/Test");
            http.Request.Method = method;
            if (accept != null) http.Request.Headers.Accept = accept;
            if (fetchMode != null) http.Request.Headers["Sec-Fetch-Mode"] = fetchMode;
            http.Response.Body = new MemoryStream();
            if (cookie != null) http.Request.Headers.Cookie = cookie;
            if (forwardedHost != null) { http.Request.Headers["X-Forwarded-Host"] = forwardedHost; http.Request.Headers["X-Tenant-Id"] = B.ToString(); }
            services.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
            var metadata = new List<object>();
            if (!publicEndpoint && !login) metadata.Add(new AuthorizeAttribute { Roles = "Admin" });
            if (blocked) metadata.Add(new UnavailableInTenantHostingAttribute());
            http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test"));
            var app = new ApplicationBuilder(services);
            app.UseMiddleware<TenantHostMiddleware>();
            app.UseAuthentication();
            app.UseMiddleware<TenantScopeMiddleware>();
            app.UseMiddleware<TenantEndpointBoundaryMiddleware>();
            app.UseAuthorization();
            app.Run(async context =>
            {
                context.Items["handlerReached"] = true;
                context.Items["tenant"] = context.RequestServices.GetRequiredService<ITenantContext>().Tenant.Id;
                context.Items["admin"] = context.User.IsInRole("Admin");
                context.Items["staff"] = context.User.IsInRole("Staff");
                if (login)
                {
                    var controller = ActivatorUtilities.CreateInstance<AccountController>(context.RequestServices);
                    controller.ControllerContext = new ControllerContext { HttpContext = context,
                        RouteData = new Microsoft.AspNetCore.Routing.RouteData(),
                        ActionDescriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor() };
                    var result = await controller.Login(new LoginViewModel { Email = "user@example.com", Password = Password });
                    context.Response.StatusCode = result is RedirectResult ? 302 : 400;
                }
            });
            try { await app.Build()(http); }
            finally { services.GetRequiredService<IHttpContextAccessor>().HttpContext = null; }
            return http;
        }

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }
}
