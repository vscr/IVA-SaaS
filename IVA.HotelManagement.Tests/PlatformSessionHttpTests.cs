extern alias WebHost;

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;
using Mfa = WebHost::IVA.HotelManagement.Web.Platform.PlatformMfa;
using PlatformOptions = WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions;
using LocalSqlFact = IVA.HotelManagement.Tests.TenantDataIsolationTests.LocalSqlFactAttribute;
using LocalSqlTheory = IVA.HotelManagement.Tests.TenantDataIsolationTests.LocalSqlTheoryAttribute;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformSessionHttpTests
{
    private const string AppCookie = "__Host-IVA.Tenant.Identity";
    private const string PendingCookie = "__Host-IVA.Platform.Pending";

    [LocalSqlTheory]
    [InlineData(false, "refresh")]
    [InlineData(true, "refresh")]
    [InlineData(false, "restart")]
    [InlineData(true, "restart")]
    [InlineData(false, "stamp")]
    [InlineData(true, "stamp")]
    public async Task Real_mfa_session_survives_two_hour_refresh_and_restart_or_returns_to_form_after_stamp_change(bool remember, string scenario)
    {
        var clock = new SessionClock();
        var refreshed = 0;
        void Configure(IServiceCollection services)
        {
            SecureCookies(services, clock);
            services.Configure<SecurityStampValidatorOptions>(o =>
            {
                o.TimeProvider = clock;
                var next = o.OnRefreshingPrincipal;
                o.OnRefreshingPrincipal = async c => { if (next != null) await next(c); Interlocked.Increment(ref refreshed); };
            });
        }
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: Configure, persistentKeys: true);
        var browser = new CookieContainer();
        using (var client = Browser(host, IsolatedSaasHost.PlatformHost, browser))
            await SignInOwner(client, remember);
        await AssertTicket(host, browser, remember);
        clock.Advance(TimeSpan.FromHours(2));
        if (scenario == "restart") await host.RestartAsync(configureServices: Configure);
        if (scenario == "stamp")
        {
            await using var scope = host.Services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.UpdateSecurityStampAsync((await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!)).Succeeded);
        }
        using var resumed = Browser(host, IsolatedSaasHost.PlatformHost, browser);
        using var platform = await resumed.GetAsync("/Platform");
        using var login = await resumed.GetAsync("/Platform/Login");
        if (scenario == "stamp")
        {
            Assert.Equal(HttpStatusCode.Redirect, platform.StatusCode);
            Assert.Contains("/Platform/Login", platform.Headers.Location!.OriginalString);
            await AssertLoginForm(login);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, platform.StatusCode);
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/Platform", login.Headers.Location?.OriginalString);
            Assert.True(refreshed > 0);
            await AssertTicket(host, browser, remember);
        }
    }

    // H6-0'da aynı akış Login -> /Platform -> 404 üretti; artık yeni forma ulaşmalı.
    [LocalSqlFact]
    public async Task Owner_mismatch_clears_the_session_and_reaches_login_without_404()
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => SecureCookies(s));
        var browser = new CookieContainer(); using var client = Browser(host, IsolatedSaasHost.PlatformHost, browser);
        var key = await SignInOwner(client, false);
        await using (var scope = host.Services.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value.Owners.Clear();
        using var platform = await client.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, platform.StatusCode);
        Assert.Contains("/Platform/Login", platform.Headers.Location!.OriginalString);
        AssertDeletedCookies(platform);
        using var login = await client.GetAsync("/Platform/Login");
        await AssertLoginForm(login);
        await using (var scope = host.Services.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value.Owners.Add(IsolatedSaasHost.PlatformEmail);
        await SignInOwner(client, false, key, offset: 1);
    }

    [LocalSqlTheory]
    [InlineData("claims", "/Platform")]
    [InlineData("claims", "/Platform/Login")]
    [InlineData("claims", "post-valid-csrf")]
    [InlineData("claims", "post-no-csrf")]
    [InlineData("mfa", "/Platform")]
    [InlineData("stamp", "/Platform")]
    public async Task Invalid_sessions_clear_both_cookies_and_reauthenticate_only_after_password_and_totp(string mutation, string entry)
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => SecureCookies(s));
        var browser = new CookieContainer(); using var client = Browser(host, IsolatedSaasHost.PlatformHost, browser);
        string? stalePending = null;
        var key = await SignInOwner(client, false, observed: password => stalePending = password.Headers.GetValues("Set-Cookie")
            .Single(h => h.StartsWith(PendingCookie + "=", StringComparison.Ordinal)));
        var csrf = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, "/Platform"), "__RequestVerificationToken");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            if (mutation == "stamp")
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                Assert.True((await users.UpdateSecurityStampAsync((await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!)).Succeeded);
            }
            else
            {
                var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
                var cookie = browser.GetCookies(SecureUri(client.BaseAddress!))[AppCookie]!;
                var ticket = options.TicketDataFormat.Unprotect(cookie.Value)!;
                foreach (var identity in ticket.Principal.Identities)
                    foreach (var claim in identity.Claims.Where(c => mutation == "mfa" ? c.Type == Mfa.MfaClaim : c.Type is ClaimTypes.Email or ClaimTypes.Name).ToArray())
                        identity.RemoveClaim(claim);
                browser.SetCookies(SecureUri(client.BaseAddress!), AppCookie + "=" + options.TicketDataFormat.Protect(ticket) + "; Path=/; Secure; HttpOnly");
            }
        }
        browser.SetCookies(SecureUri(client.BaseAddress!), stalePending!);
        HttpResponseMessage response;
        if (entry.StartsWith("post-", StringComparison.Ordinal))
        {
            var fields = new Dictionary<string, string> { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password };
            if (entry == "post-valid-csrf") fields["__RequestVerificationToken"] = csrf;
            response = await client.PostAsync("/Platform/Login", new FormUrlEncodedContent(fields));
        }
        else response = await client.GetAsync(entry);
        using (response)
        {
            AssertDeletedCookies(response);
            if (entry == "/Platform")
            {
                Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
                var target = response.Headers.Location!;
                using var form = await client.GetAsync(target.IsAbsoluteUri ? target.PathAndQuery : target.OriginalString);
                await AssertLoginForm(form); // En fazla bir yönlendirme; Login yeniden yönlendirmez.
            }
            else await AssertLoginForm(response);
        }
        Assert.Null(browser.GetCookies(SecureUri(client.BaseAddress!))[AppCookie]);
        Assert.Null(browser.GetCookies(SecureUri(client.BaseAddress!))[PendingCookie]);
        await SignInOwner(client, false, key, offset: 1);
    }

    [LocalSqlFact]
    public async Task Real_non_owner_password_on_platform_must_leave_the_generic_login_form()
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => SecureCookies(s));
        await AddHotel(host);
        using var client = Browser(host, IsolatedSaasHost.PlatformHost, new CookieContainer());
        using var response = await IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login", new()
            { ["Email"] = "hotel-session@example.test", ["Password"] = IsolatedSaasHost.Password });
        await AssertLoginForm(response);
        Assert.Contains("E-posta veya şifre hatalı.", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    [LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_browser_host_only_cookies_keep_hotel_session_when_platform_session_is_rejected(bool remember)
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => SecureCookies(s));
        await AddHotel(host);
        var browser = new CookieContainer();
        using var platform = Browser(host, IsolatedSaasHost.PlatformHost, browser);
        await SignInOwner(platform, remember);
        using var hotel = Browser(host, "hotel-session.acceptance.localhost", browser);
        await IsolatedSaasHost.LoginAsync(hotel, "hotel-session@example.test");
        var hotelCookie = browser.GetCookies(SecureUri(hotel.BaseAddress!))[AppCookie]!;
        var platformCookie = browser.GetCookies(SecureUri(platform.BaseAddress!))[AppCookie]!;
        Assert.True(hotelCookie.Value != platformCookie.Value, "Host çerezleri farklı olmalı.");
        Assert.Equal("hotel-session.acceptance.localhost", hotelCookie.Domain);
        Assert.Equal(IsolatedSaasHost.PlatformHost, platformCookie.Domain);
        Assert.True(hotelCookie.Secure); Assert.True(platformCookie.Secure);
        foreach (var path in new[] { "/Platform", "/Platform/Login" })
        {
            using var hidden = await hotel.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.DoesNotContain(hidden.Headers.TryGetValues("Set-Cookie", out var headers) ? headers : [], h => h.StartsWith(AppCookie + "="));
        }
        using (var intact = await hotel.GetAsync("/Setup")) Assert.Equal(HttpStatusCode.OK, intact.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            scope.ServiceProvider.GetRequiredService<IOptions<PlatformOptions>>().Value.Owners.Clear();
        using var rejected = await platform.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        using (var form = await platform.GetAsync("/Platform/Login")) await AssertLoginForm(form);
        Assert.True(hotelCookie.Value == browser.GetCookies(SecureUri(hotel.BaseAddress!))[AppCookie]!.Value, "Otel çerezi değişmemeli.");
        using var stillIntact = await hotel.GetAsync("/Setup");
        Assert.Equal(HttpStatusCode.OK, stillIntact.StatusCode);
    }

    private static async Task AssertTicket(IsolatedSaasHost host, CookieContainer browser, bool remember)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var cookie = browser.GetCookies(new Uri($"https://{IsolatedSaasHost.PlatformHost}:{host.Port}"))[AppCookie];
        Assert.NotNull(cookie);
        var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
        var ticket = options.TicketDataFormat.Unprotect(cookie.Value)!;
        Assert.NotNull(ticket); Assert.Equal(remember, ticket.Properties.IsPersistent);
        Assert.True(ticket.Principal.HasClaim(Mfa.MfaClaim, Mfa.MfaValue));
        Assert.Equal(IsolatedSaasHost.PlatformEmail, ticket.Principal.FindFirstValue(ClaimTypes.Email));
        Assert.Equal(IsolatedSaasHost.PlatformEmail, ticket.Principal.FindFirstValue(ClaimTypes.Name));
    }

    [LocalSqlFact]
    public async Task Mfa_owner_login_never_returns_to_an_auth_page_or_non_platform_target()
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => SecureCookies(s));
        using var client = Browser(host, IsolatedSaasHost.PlatformHost, new CookieContainer());
        await SignInOwner(client, false);
        foreach (var target in new[] { "/Platform/Login", "/Platform/TwoFactor", "/Platform/Logout/", "/Admin/Login",
                     "https://external.example.test/", "//external.example.test/", "/Platform/%2e%2e/Home" })
        {
            using var login = await client.GetAsync("/Platform/Login?returnUrl=" + Uri.EscapeDataString(target));
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/Platform", login.Headers.Location?.OriginalString);
            using var console = await client.GetAsync(login.Headers.Location);
            Assert.Equal(HttpStatusCode.OK, console.StatusCode);
        }
    }

    private static async Task<string> SignInOwner(HttpClient client, bool remember, string? key = null, int offset = 0,
        Action<HttpResponseMessage>? observed = null)
    {
        using var password = await IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login", new()
            { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password, ["RememberMe"] = remember.ToString() });
        Assert.Equal(HttpStatusCode.Redirect, password.StatusCode);
        Assert.Equal("/Platform/TwoFactor", password.Headers.Location?.OriginalString);
        observed?.Invoke(password);
        var page = await IsolatedSaasHost.PageAsync(client, "/Platform/TwoFactor");
        key ??= Regex.Match(page, "<code id=\"setup-key\">([A-Z2-7]+)</code>").Groups[1].Value;
        Assert.NotEmpty(key);
        using var complete = await client.PostAsync("/Platform/TwoFactor", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["code"] = MfaTestCodes.At(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset),
              ["__RequestVerificationToken"] = IsolatedSaasHost.Input(page, "__RequestVerificationToken") }));
        Assert.True(complete.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect);
        using var allowed = await client.GetAsync("/Platform"); Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        return key;
    }

    private static void AssertDeletedCookies(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var headers));
        foreach (var name in new[] { AppCookie, PendingCookie })
            Assert.Contains(headers!, h => h.StartsWith(name + "=;", StringComparison.Ordinal) && h.Contains("expires=", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertLoginForm(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Null(response.Headers.Location);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("action=\"/Platform/Login\"", html); Assert.Contains("name=\"__RequestVerificationToken\"", html);
    }

    private static void SecureCookies(IServiceCollection services, TimeProvider? clock = null)
    {
        foreach (var (scheme, name) in new[] { (IdentityConstants.ApplicationScheme, AppCookie), (Mfa.Scheme, PendingCookie) })
            services.Configure<CookieAuthenticationOptions>(scheme, o =>
            { o.Cookie.Name = name; o.Cookie.SecurePolicy = CookieSecurePolicy.Always; if (clock != null) o.TimeProvider = clock; });
    }

    // Gerçek MVC/Kestrel HTTP hattı, güvenilen HTTPS sonlandırıcısının arkasında çalışır.
    // Ortak tarayıcı deposu Secure/__Host çerezlerini HTTPS origin'e göre taşır; dış ağ yoktur.
    private static HttpClient Browser(IsolatedSaasHost host, string name, CookieContainer browser)
    {
        var transport = host.Client(name, useCookies: false);
        return new HttpClient(new BrowserHandler(transport, browser)) { BaseAddress = transport.BaseAddress };
    }
    private static Uri SecureUri(Uri uri) => new UriBuilder(uri) { Scheme = "https" }.Uri;
    private sealed class BrowserHandler(HttpClient transport, CookieContainer browser) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var origin = SecureUri(request.RequestUri!);
            using var forwarded = new HttpRequestMessage(request.Method, request.RequestUri) { Content = request.Content };
            foreach (var header in request.Headers) forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            forwarded.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
            var cookies = browser.GetCookieHeader(origin);
            if (cookies.Length > 0) forwarded.Headers.TryAddWithoutValidation("Cookie", cookies);
            var response = await transport.SendAsync(forwarded, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var headers))
                foreach (var header in headers) browser.SetCookies(origin, header);
            return response;
        }
        protected override void Dispose(bool disposing) { if (disposing) transport.Dispose(); base.Dispose(disposing); }
    }

    private sealed class SessionClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }

    private static async Task AddHotel(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { Email = "hotel-session@example.test", UserName = "hotel-session@example.test", FullName = "Synthetic Hotel", EmailConfirmed = true };
        Assert.True((await users.CreateAsync(user, IsolatedSaasHost.Password)).Succeeded);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var id = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = id, Slug = "hotel-session", Name = "Synthetic Hotel", IsActive = true,
            Domains = [new TenantDomain { Host = "hotel-session.acceptance.localhost", IsPrimary = true, VerifiedAt = DateTime.UtcNow }] });
        db.TenantMemberships.Add(new TenantMembership { TenantId = id, UserId = user.Id, Role = TenantRole.Owner, IsActive = true });
        await db.SaveChangesAsync();
    }
}
