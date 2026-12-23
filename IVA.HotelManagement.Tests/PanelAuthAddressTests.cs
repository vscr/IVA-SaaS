using System.Net;
using System.Reflection;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 07.11.2026: panel sign-in moved from /Account/... to /Admin/... (hotel) and /Platform/... (platform console).
public sealed class PanelAuthPathsTests
{
    [Theory]
    [InlineData("Login", "/Admin/Login", "/Platform/Login")]
    [InlineData("", "/Admin/Login", "/Platform/Login")]
    [InlineData("login", "/Admin/Login", "/Platform/Login")]
    [InlineData("Logout", "/Admin/Logout", "/Platform/Logout")]
    [InlineData("ChangePassword", "/Admin/ChangePassword", "/Platform/ChangePassword")]
    [InlineData("AccessDenied", "/Admin/AccessDenied", "/Platform/AccessDenied")]
    [InlineData("ForgotPassword", "/Admin/ForgotPassword", null)]
    [InlineData("ResetPassword", "/Admin/ResetPassword", null)]
    [InlineData("PlatformTwoFactor", "/Admin/TwoFactor", "/Platform/TwoFactor")]
    [InlineData("PlatformRecoveryCodes", null, "/Platform/RecoveryCodes")]
    [InlineData("Unknown", null, null)]
    public void OldAccountAddressesMapToEachHostsNewAddress(string action, string? hotel, string? platform)
    {
        Assert.Equal(hotel, PanelAuthPaths.LegacyTarget(action, platform: false));
        Assert.Equal(platform, PanelAuthPaths.LegacyTarget(action, platform: true));
    }

    [Fact]
    public void EachHostServesOnlyItsOwnSignInAddresses()
    {
        Assert.Equal("/Admin/Login", PanelAuthPaths.CanonicalFor("/Platform/Login", platform: false));
        Assert.Equal("/Platform/Login", PanelAuthPaths.CanonicalFor("/admin/login", platform: true));
        Assert.Equal("/Admin/TwoFactor", PanelAuthPaths.CanonicalFor("/Platform/TwoFactor", platform: false));
        Assert.Null(PanelAuthPaths.CanonicalFor("/Platform/RecoveryCodes", platform: false));
        Assert.Null(PanelAuthPaths.CanonicalFor("/Admin/ForgotPassword", platform: true));
        Assert.True(PanelAuthPaths.IsHotelAuthPath("/admin/login/"));
        Assert.True(PanelAuthPaths.IsHotelAuthPath("/Admin/ResetPassword"));
        Assert.False(PanelAuthPaths.IsHotelAuthPath("/Admin/Dashboard"));
        Assert.False(PanelAuthPaths.IsHotelAuthPath("/Admin/LoginX"));
        Assert.True(PanelAuthPaths.IsPlatformAuthPath("/platform/twofactor"));
        Assert.False(PanelAuthPaths.IsPlatformAuthPath("/Platform/Leads"));
        Assert.True(PanelAuthPaths.ServedOnHost("/Admin/Login", platform: false));
        Assert.False(PanelAuthPaths.ServedOnHost("/Admin/Login", platform: true));
        Assert.True(PanelAuthPaths.ServedOnHost("/platform/twofactor/", platform: true));
        Assert.False(PanelAuthPaths.ServedOnHost("/Platform/TwoFactor", platform: false));
        Assert.False(PanelAuthPaths.ServedOnHost("/Platform/RecoveryCodes", platform: false));
        Assert.True(PanelAuthPaths.ServedOnHost("/Account/Login", platform: true));
        Assert.True(PanelAuthPaths.ServedOnHost("/Account", platform: false));
        Assert.True(PanelAuthPaths.ServedOnHost("/Admin/Account/Login", platform: false));
        Assert.False(PanelAuthPaths.ServedOnHost("/Admin/Account/Login", platform: true));
    }

    [Theory]
    [InlineData(false, "https://otel.example/Admin/Login?ReturnUrl=%2FAdmin%2FCalendar", "https://otel.example/Admin/Login?ReturnUrl=%2FAdmin%2FCalendar")]
    [InlineData(true, "https://platform.example/Admin/Login?ReturnUrl=%2FPlatform%2FLeads", "https://platform.example/Platform/Login?ReturnUrl=%2FPlatform%2FLeads")]
    [InlineData(true, "https://platform.example/Admin/AccessDenied?ReturnUrl=%2FPlatform", "https://platform.example/Platform/AccessDenied?ReturnUrl=%2FPlatform")]
    [InlineData(true, "/Admin/Login", "/Platform/Login")]
    [InlineData(true, "https://platform.example/Admin/Login?ReturnUrl=%2FAdmin%2FLogin", "https://platform.example/Platform/Login?ReturnUrl=%2FAdmin%2FLogin")]
    public void CookieChallengeGoesToTheHostsOwnSignInPage(bool platform, string challenge, string expected)
    {
        var request = new TenantRequest();
        if (platform) request.MarkPlatform();
        using var services = new ServiceCollection()
            .AddSingleton(Options.Create(new TenantHostingOptions { EnableMultiTenantHosting = true }))
            .AddSingleton(request).BuildServiceProvider();
        Assert.Equal(expected, PanelAuthPaths.ForHost(new DefaultHttpContext { RequestServices = services }, challenge));
    }

    [Fact]
    public void SignInControllersAnswerOnlyUnderAdminOrPlatformAndOldAddressesOnlyRedirect()
    {
        static IEnumerable<(string Action, string Template)> Routes(Type controller) => controller
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes().OfType<IRouteTemplateProvider>()
                .Where(r => r.Template != null).Select(r => (m.Name, r.Template!)));
        var routes = Routes(typeof(AccountController)).Concat(Routes(typeof(TenantAccountRecoveryController))).ToList();
        Assert.NotEmpty(routes);
        Assert.Null(typeof(TenantAccountRecoveryController).GetCustomAttribute<Microsoft.AspNetCore.Mvc.RouteAttribute>());
        foreach (var (action, template) in routes)
        {
            if (action == nameof(AccountController.LegacyRedirect))
                Assert.True(template.StartsWith("/Account", StringComparison.Ordinal) || template.StartsWith("/Admin/Account", StringComparison.Ordinal), template);
            else
                Assert.True(template.StartsWith("/Admin/", StringComparison.Ordinal) || template.StartsWith("/Platform/", StringComparison.Ordinal), $"{action}: {template}");
        }
        var auth = File.ReadAllText(Path.Combine(ProvaLiveTestFindingsTests.RepositoryRoot(), "IVA.HotelManagement.Web", "Extensions", "ApplicationBuilderExtensions.cs"));
        Assert.DoesNotContain("pattern: \"Account/", auth);
    }
}

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelSignInLivesUnderAdminAndPlatformWhileOldAccountAddressesRedirect()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "signin-a");
        using var hotel = host.Client(a.Host);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);

        // Old addresses move permanently; 308 keeps the method and form, the query (returnUrl) is kept, and browsers keep
        // the #code fragment of an old reset e-mail link across the redirect.
        foreach (var (client, old, target) in new[] {
            (hotel, "/Account/Login?returnUrl=%2FAdmin%2FCalendar", "/Admin/Login?returnUrl=%2FAdmin%2FCalendar"),
            (hotel, "/Account", "/Admin/Login"), (hotel, "/account/login", "/Admin/Login"), (hotel, "/Admin/Account/Login", "/Admin/Login"),
            (hotel, "/Account/Logout", "/Admin/Logout"), (hotel, "/Account/ChangePassword", "/Admin/ChangePassword"),
            (hotel, "/Account/AccessDenied", "/Admin/AccessDenied"), (hotel, "/Account/ForgotPassword", "/Admin/ForgotPassword"),
            (hotel, "/Account/ResetPassword", "/Admin/ResetPassword"), (hotel, "/Account/PlatformTwoFactor", "/Admin/TwoFactor"),
            (platform, "/Account/Login?ReturnUrl=%2FPlatform%2FLeads", "/Platform/Login?ReturnUrl=%2FPlatform%2FLeads"),
            (platform, "/Account/Logout", "/Platform/Logout"), (platform, "/Account/PlatformTwoFactor", "/Platform/TwoFactor"),
            (platform, "/Account/PlatformRecoveryCodes", "/Platform/RecoveryCodes"), (platform, "/Account/ChangePassword", "/Platform/ChangePassword") })
        {
            using var moved = await client.GetAsync(old);
            Assert.Equal(HttpStatusCode.PermanentRedirect, moved.StatusCode);
            Assert.Equal(target, moved.Headers.Location!.OriginalString);
        }
        foreach (var (client, missing) in new[] { (hotel, "/Account/PlatformRecoveryCodes"), (hotel, "/Account/Unknown"),
            (platform, "/Account/ForgotPassword"), (platform, "/Account/ResetPassword") })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(missing)).StatusCode);
        using (var oldForm = await hotel.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string> { ["Email"] = a.Email })))
        { Assert.Equal(HttpStatusCode.PermanentRedirect, oldForm.StatusCode); Assert.Equal("/Admin/Login", oldForm.Headers.Location!.OriginalString); }

        // Host boundary: a hotel host never opens /Platform/..., the platform host never opens /Admin/... — not even
        // as a sign-in challenge, for GET or POST.
        foreach (var path in new[] { "/Platform", "/Platform/Login", "/Platform/Logout", "/Platform/ChangePassword", "/Platform/AccessDenied",
            "/Platform/TwoFactor", "/Platform/RecoveryCodes", "/Platform/Leads" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await hotel.GetAsync(path)).StatusCode);
            using var post = await hotel.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>()));
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        }
        foreach (var path in new[] { "/Admin", "/Admin/Login?ReturnUrl=%2FPlatform", "/Admin/Logout", "/Admin/ChangePassword", "/Admin/AccessDenied",
            "/Admin/ForgotPassword", "/Admin/ResetPassword", "/Admin/TwoFactor", "/Admin/Account/Login", "/Admin/Dashboard", "/Admin/Branding" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(path)).StatusCode);
            using var post = await platform.PostAsync(path, new FormUrlEncodedContent(new Dictionary<string, string>()));
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
        }

        // An old reset e-mail link (/Account/ResetPassword#code=...): the fragment never reaches the server, the 308
        // lands on the new page, whose script reads the code the browser carried over.
        using (var oldLink = await hotel.GetAsync("/Account/ResetPassword"))
        {
            Assert.Equal(HttpStatusCode.PermanentRedirect, oldLink.StatusCode);
            var reset = await IsolatedSaasHost.PageAsync(hotel, oldLink.Headers.Location!.OriginalString);
            Assert.Contains("action=\"/Admin/ResetPassword\"", reset); Assert.Contains("id=\"recovery-code\"", reset);
            Assert.Contains("account-recovery.js", reset);
        }

        // Cookie challenges point at the new pages on both hosts.
        using (var challenge = await hotel.GetAsync("/Admin/Calendar"))
        { Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode); Assert.Equal("/Admin/Login", challenge.Headers.Location!.AbsolutePath); Assert.Contains("ReturnUrl=%2FAdmin%2FCalendar", challenge.Headers.Location.Query); }
        using (var challenge = await platform.GetAsync("/Platform/Leads"))
        { Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode); Assert.Equal("/Platform/Login", challenge.Headers.Location!.AbsolutePath); Assert.Contains("ReturnUrl=%2FPlatform%2FLeads", challenge.Headers.Location.Query); }

        var hotelLogin = await IsolatedSaasHost.PageAsync(hotel, "/Admin/Login");
        Assert.Contains("action=\"/Admin/Login\"", hotelLogin); Assert.Contains("href=\"/Admin/ForgotPassword\"", hotelLogin);
        Assert.DoesNotContain("/Account/", hotelLogin);
        Assert.Contains("action=\"/Admin/ForgotPassword\"", await IsolatedSaasHost.PageAsync(hotel, "/Admin/ForgotPassword"));
        var platformLogin = await IsolatedSaasHost.PageAsync(platform, "/Platform/Login");
        Assert.Contains("action=\"/Platform/Login\"", platformLogin); Assert.DoesNotContain("/Account/", platformLogin);

        // Antiforgery stays on the new addresses: a form without its token signs nobody in or out.
        using (var noToken = await hotel.PostAsync("/Admin/Login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["Email"] = a.Email, ["Password"] = IsolatedSaasHost.Password })))
        {
            Assert.Equal(HttpStatusCode.OK, noToken.StatusCode);
            Assert.Contains("Giriş formunun süresi doldu", System.Net.WebUtility.HtmlDecode(await noToken.Content.ReadAsStringAsync()));
        }
        await IsolatedSaasHost.LoginAsync(hotel, a.Email);
        var dashboard = await IsolatedSaasHost.PageAsync(hotel, "/Admin/Dashboard");
        Assert.Contains("action=\"/Admin/Logout\"", dashboard); Assert.Contains("href=\"/Admin/ChangePassword\"", dashboard);
        Assert.DoesNotContain("/Account/", dashboard);
        Assert.Contains("action=\"/Admin/ChangePassword\"", await IsolatedSaasHost.PageAsync(hotel, "/Admin/ChangePassword"));
        using (var noToken = await hotel.PostAsync("/Admin/Logout", new FormUrlEncodedContent(new Dictionary<string, string>())))
            Assert.Equal(HttpStatusCode.BadRequest, noToken.StatusCode);
        using (var signedIn = await hotel.GetAsync("/Admin/Login")) Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
        using (var logout = await IsolatedSaasHost.PostAsync(hotel, "/Admin/Dashboard", "/Admin/Logout", new()))
            Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        using (var signedOut = await hotel.GetAsync("/Admin/Dashboard"))
            Assert.Equal("/Admin/Login", signedOut.Headers.Location!.AbsolutePath);

        // The login rate limit still guards the new address (10 per minute per IP); the hotel page is the same bucket.
        var form = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(hotel, "/Admin/Login"), "__RequestVerificationToken");
        var limited = false;
        for (var i = 0; i < 11 && !limited; i++)
        {
            using var attempt = await hotel.PostAsync("/Admin/Login", new FormUrlEncodedContent(new Dictionary<string, string>
                { ["__RequestVerificationToken"] = form, ["Email"] = "nobody@example.test", ["Password"] = "Wrong-password-1" }));
            limited = attempt.StatusCode == HttpStatusCode.TooManyRequests;
            if (!limited) Assert.Equal(HttpStatusCode.OK, attempt.StatusCode);
        }
        Assert.True(limited);
        using (var platformBucket = await platform.PostAsync("/Platform/Login", new FormUrlEncodedContent(new Dictionary<string, string>())))
            Assert.Equal(HttpStatusCode.TooManyRequests, platformBucket.StatusCode);
    }
}
