extern alias WebHost;

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Mfa = WebHost::IVA.HotelManagement.Web.Platform.PlatformMfa;
using Store = WebHost::IVA.HotelManagement.Web.Platform.ProtectedIdentityUserStore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformMfaHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task EnrollmentQrDecodesAtMobileSizesAndItsTotpCompletesTheExistingChallenge()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        using var client = host.Client(IsolatedSaasHost.PlatformHost);
        using (var anonymous = await client.GetAsync("/Platform/TwoFactor"))
        {
            Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
            Assert.DoesNotContain("setup-qr", await anonymous.Content.ReadAsStringAsync());
        }
        await Begin(client);
        using var setup = await client.GetAsync("/Platform/TwoFactor");
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.True(setup.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", setup.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("DENY", setup.Headers.GetValues("X-Frame-Options").Single());
        var html = await setup.Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        var match = Regex.Match(html, "id=\"setup-qr\"[^>]*src=\"([^\"]+)\"");
        Assert.True(match.Success, "Enrollment must embed its local PNG, with no external QR URL.");
        var source = WebUtility.HtmlDecode(match.Groups[1].Value);
        Assert.True(source.StartsWith("data:image/png;base64,", StringComparison.Ordinal), "QR must be an inline PNG.");
        var png = Convert.FromBase64String(source["data:image/png;base64,".Length..]);
        var manual = Regex.Match(html, "<code id=\"setup-key\">([A-Z2-7]+)</code>").Groups[1].Value;
        Assert.NotEmpty(manual);
        string? secret = null;
        foreach (var width in new[] { 0, 240, 320 })
        {
            var decoded = SyntheticAuthenticatorQrTests.Decode(png, width);
            Assert.True(decoded != null, $"Generated enrollment PNG must be independently readable at display width {width}.");
            var uri = new Uri(decoded!.Text);
            Assert.Equal("otpauth", uri.Scheme);
            Assert.Equal("totp", uri.Host);
            Assert.Equal("IVA Platform:" + IsolatedSaasHost.PlatformEmail, Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/'));
            var query = QueryHelpers.ParseQuery(uri.Query);
            Assert.Equal(5, query.Count);
            Assert.Equal("IVA Platform", query["issuer"].ToString());
            Assert.Equal("SHA1", query["algorithm"].ToString());
            Assert.Equal("6", query["digits"].ToString());
            Assert.Equal("30", query["period"].ToString());
            secret = query["secret"].ToString();
            Assert.True(secret == manual, "QR and manual enrollment must use the same pending authenticator key.");
        }
        using (var enrolled = await Submit(client, Code(secret!)))
        {
            Assert.Equal(HttpStatusCode.OK, enrolled.StatusCode);
            Assert.Equal(10, RecoveryCodes(await enrolled.Content.ReadAsStringAsync()).Length);
            Assert.DoesNotContain("setup-qr", await enrolled.Content.ReadAsStringAsync());
        }
        using (var allowed = await client.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var returning = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(returning);
        var challenge = await IsolatedSaasHost.PageAsync(returning, "/Platform/TwoFactor");
        Assert.DoesNotContain("id=\"setup-qr\"", challenge);
        Assert.DoesNotContain("setup-key", challenge);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task LogoutRevokesCopiedPendingChallengeAndNextPasswordStartsFreshChallenge()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var jar = new CookieContainer();
        using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        await Begin(client);
        using var copied = host.Client(IsolatedSaasHost.PlatformHost, CopyCookies(jar, client.BaseAddress!, client.BaseAddress!));
        using var logout = await IsolatedSaasHost.PostAsync(client, "/Platform/TwoFactor", "/Platform/Logout", new());
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
        using (var revoked = await copied.GetAsync("/Platform/TwoFactor")) Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        await Begin(client);
        Assert.NotEmpty(await SetupKey(client));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("member")]
    [InlineData("missing")]
    [InlineData("revoked")]
    public async Task PlatformAccountOnHotelHostStillRequiresMfaAndActiveTenantMembership(string scenario)
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        await AddHotel(host, scenario != "missing");
        using var hotel = host.Client("hotel-mfa.acceptance.localhost");
        using var password = await IsolatedSaasHost.PostAsync(hotel, "/Admin/Login", "/Admin/Login", new()
            { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password });
        if (scenario == "missing")
        {
            Assert.Equal(HttpStatusCode.OK, password.StatusCode);
            using var setup = await hotel.GetAsync("/Admin/TwoFactor");
            Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
            return;
        }
        Assert.Equal(HttpStatusCode.Redirect, password.StatusCode);
        var key = await SetupKey(hotel);
        if (scenario == "revoked")
        {
            await using var scope = host.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.TenantMemberships.SingleAsync()).IsActive = false;
            await db.SaveChangesAsync();
            using var revoked = await hotel.GetAsync("/Admin/TwoFactor");
            Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
            return;
        }
        using (var blocked = await hotel.GetAsync("/Setup")) Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        using (var enrolled = await Submit(hotel, Code(key))) Assert.Equal(HttpStatusCode.OK, enrolled.StatusCode);
        using var allowed = await hotel.GetAsync("/Setup");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("wrong-password")]
    [InlineData("tampered-cookie")]
    [InlineData("security-stamp")]
    [InlineData("owner-removed")]
    [InlineData("newer-challenge")]
    public async Task InvalidOrRevokedPasswordChallengeCannotReadSetupKey(string scenario)
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var jar = new CookieContainer();
        using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        if (scenario == "wrong-password")
        {
            using var wrong = await IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login", new()
                { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = "WrongSyntheticPassword123!" });
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        }
        else
        {
            await Begin(client);
            var unconfirmedKey = await SetupKey(client);
            await using var scope = host.Services.CreateAsyncScope();
            if (scenario == "tampered-cookie")
            {
                var cookie = jar.GetCookies(client.BaseAddress!).Cast<Cookie>().Single(c => c.Name == "IVA.Platform.Pending");
                jar.Add(client.BaseAddress!, new Cookie(cookie.Name, cookie.Value + "tampered", "/"));
            }
            if (scenario == "security-stamp")
            {
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                Assert.True((await users.UpdateSecurityStampAsync((await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!)).Succeeded);
            }
            if (scenario == "owner-removed") scope.ServiceProvider.GetRequiredService<IOptions<WebHost::IVA.HotelManagement.Web.Platform.PlatformOptions>>().Value.Owners.Clear();
            if (scenario == "newer-challenge")
            {
                using var newer = host.Client(IsolatedSaasHost.PlatformHost);
                await Begin(newer);
                Assert.NotEqual(unconfirmedKey, await SetupKey(newer));
            }
        }
        using var blocked = await client.GetAsync("/Platform/TwoFactor");
        Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        Assert.DoesNotContain("setup-key", await blocked.Content.ReadAsStringAsync());
        using var platform = await client.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, platform.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PasswordOnlyCannotEnterPlatformAndEnrollmentProtectsSecretsAndRejectsReplay()
    {
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s =>
            s.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero));
        using var client = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(client, "https://external.example.test/steal");
        using (var blocked = await client.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        var key = await SetupKey(client);
        var code = Code(key);
        using (var csrf = await client.PostAsync("/Platform/TwoFactor", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code })))
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using var enrolled = await Submit(client, code);
        Assert.Equal(HttpStatusCode.OK, enrolled.StatusCode);
        Assert.True(enrolled.Headers.CacheControl?.NoStore);
        var html = await enrolled.Content.ReadAsStringAsync();
        var recovery = RecoveryCodes(html);
        Assert.Equal(10, recovery.Length);
        Assert.Contains("href=\"/Platform\"", html);
        Assert.DoesNotContain(key, html);
        using (var platform = await client.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.OK, platform.StatusCode);
        // Force the security-stamp refresh path to rebuild a principal; it must preserve only the trusted MFA proof.
        using (var platform = await client.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.OK, platform.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await db.Users.SingleAsync();
            Assert.True(user.TwoFactorEnabled);
            var values = await db.UserTokens.Select(t => t.Value).ToArrayAsync();
            Assert.All(values, value => Assert.StartsWith("iva-protected-v1:", value));
            Assert.DoesNotContain(values, value => value!.Contains(key) || recovery.Any(value.Contains));
            var otherKeyring = new Store(db, new EphemeralDataProtectionProvider(), new IdentityErrorDescriber());
            Assert.Null(await otherKeyring.GetAuthenticatorKeyAsync(user, default));
        }
        using var fresh = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(fresh);
        var challenge = await IsolatedSaasHost.PageAsync(fresh, "/Platform/TwoFactor");
        Assert.DoesNotContain("setup-key", challenge);
        using (var replay = await Submit(fresh, code))
        { Assert.Equal(HttpStatusCode.OK, replay.StatusCode); Assert.Contains("validation-summary-errors", await replay.Content.ReadAsStringAsync()); }
        using (var allowed = await Submit(fresh, Code(key, 1)))
        { Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode); Assert.Equal("/Platform", allowed.Headers.Location?.OriginalString); }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PendingCookieIsHostBoundExpiringAndConsumedExactlyOnceUnderConcurrentPosts()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var jar = new CookieContainer();
        using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        await Begin(client);
        var key = await SetupKey(client);
        await AddHotel(host);
        using (var hotel = host.Client("hotel-mfa.acceptance.localhost", CopyCookies(jar, client.BaseAddress!, new Uri($"http://hotel-mfa.acceptance.localhost:{host.Port}"))))
        {
            using var wrongHost = await hotel.GetAsync("/Admin/TwoFactor");
            Assert.Equal(HttpStatusCode.Redirect, wrongHost.StatusCode);
        }
        var pending = jar.GetCookies(client.BaseAddress!).Cast<Cookie>().Single(c => c.Name == "IVA.Platform.Pending");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Mfa.Scheme);
            var ticket = options.TicketDataFormat.Unprotect(pending.Value)!;
            ticket.Properties.IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-10);
            ticket.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
            var expiredJar = new CookieContainer();
            expiredJar.Add(client.BaseAddress!, new Cookie(pending.Name, options.TicketDataFormat.Protect(ticket), "/"));
            using var expiredClient = host.Client(IsolatedSaasHost.PlatformHost, expiredJar);
            using var expired = await expiredClient.GetAsync("/Platform/TwoFactor");
            Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        }
        using var parallel = host.Client(IsolatedSaasHost.PlatformHost, CopyCookies(jar, client.BaseAddress!, client.BaseAddress!));
        var firstToken = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(client, "/Platform/TwoFactor"), "__RequestVerificationToken");
        var secondToken = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(parallel, "/Platform/TwoFactor"), "__RequestVerificationToken");
        var responses = await Task.WhenAll(client.PostAsync("/Platform/TwoFactor", Form(Code(key), firstToken)),
            parallel.PostAsync("/Platform/TwoFactor", Form(Code(key), secondToken)));
        try
        {
            Assert.Single(responses.Where(r => r.StatusCode == HttpStatusCode.OK));
            Assert.Single(responses.Where(r => r.StatusCode == HttpStatusCode.Redirect));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CorrectPasswordsCannotResetFailedCodeLockoutAndExpiredCodesFail()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        using var client = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(client);
        var key = await SetupKey(client);
        using (var old = await Submit(client, Code(key, -100)))
        { Assert.Equal(HttpStatusCode.OK, old.StatusCode); Assert.Contains("validation-summary-errors", await old.Content.ReadAsStringAsync()); }
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await Begin(client);
            using var rejected = await Submit(client, "invalid");
            Assert.True(rejected.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect);
        }
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(await users.IsLockedOutAsync((await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!));
        using var locked = await IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login", new()
            { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        using var platform = await client.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, platform.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RecoveryReplacesDeviceBeforeGrantingAccessAndInvalidatesOldCodesAndSessions()
    {
        await using var host = await IsolatedSaasHost.StartAsync(persistentKeys: true);
        var originalJar = new CookieContainer();
        using var original = host.Client(IsolatedSaasHost.PlatformHost, originalJar);
        await Begin(original);
        var oldKey = await SetupKey(original);
        using var enrollment = await Submit(original, Code(oldKey));
        var codes = RecoveryCodes(await enrollment.Content.ReadAsStringAsync());
        // Keys and protected Identity token data survive a graceful host recreation.
        var oldOrigin = original.BaseAddress!;
        await host.RestartAsync();
        using var previousSession = host.Client(IsolatedSaasHost.PlatformHost, CopyCookies(originalJar, oldOrigin, new Uri($"http://{IsolatedSaasHost.PlatformHost}:{host.Port}")));
        using (var persisted = await previousSession.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.OK, persisted.StatusCode);
        using var replacement = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(replacement);
        using (var recovery = await Submit(replacement, codes[0], true))
        { Assert.Equal(HttpStatusCode.Redirect, recovery.StatusCode); Assert.Equal("/Platform/TwoFactor", recovery.Headers.Location?.OriginalString); }
        using (var revoked = await previousSession.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        using (var blocked = await replacement.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode);
        var newKey = await SetupKey(replacement);
        Assert.NotEqual(oldKey, newKey);
        using (var newEnrollment = await Submit(replacement, Code(newKey)))
        {
            Assert.Equal(HttpStatusCode.OK, newEnrollment.StatusCode);
            Assert.DoesNotContain(codes[0], await newEnrollment.Content.ReadAsStringAsync());
        }
        using var again = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(again);
        using (var consumed = await Submit(again, codes[0], true)) Assert.Contains("validation-summary-errors", await consumed.Content.ReadAsStringAsync());
        using (var superseded = await Submit(again, codes[1], true)) Assert.Contains("validation-summary-errors", await superseded.Content.ReadAsStringAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SignedPasswordOnlyAndDatabaseMfaClaimsCannotBypassPolicyAndRevocationIsImmediate()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var jar = new CookieContainer();
        using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        await Begin(client);
        var key = await SetupKey(client);
        using (var enrollment = await Submit(client, Code(key))) Assert.Equal(HttpStatusCode.OK, enrollment.StatusCode);
        var signedJar = new CookieContainer();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            Assert.True((await users.AddClaimAsync(user, new Claim("amr", "mfa"))).Succeeded);
            var request = scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Tenancy.TenantRequest>();
            request.MarkPlatform();
            var principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<ApplicationUser>>().CreateAsync(user);
            Assert.False(principal.HasClaim("amr", "mfa"));
            var options = scope.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            var ticket = new AuthenticationTicket(principal, new AuthenticationProperties
                { IssuedUtc = DateTimeOffset.UtcNow, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, IdentityConstants.ApplicationScheme);
            signedJar.Add(client.BaseAddress!, new Cookie(options.Cookie.Name!, options.TicketDataFormat.Protect(ticket), "/"));
        }
        using (var passwordOnly = host.Client(IsolatedSaasHost.PlatformHost, signedJar))
        { using var blocked = await passwordOnly.GetAsync("/Platform"); Assert.Equal(HttpStatusCode.Redirect, blocked.StatusCode); }
        using (var stillAllowed = await client.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.OK, stillAllowed.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.SetTwoFactorEnabledAsync((await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!, false)).Succeeded);
        }
        using var revoked = await client.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ExhaustedRecoveryCodesRequirePasswordAndUnusedTotpToRegenerateAndRevokeOtherSessions()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var jar = new CookieContainer(); using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        await Begin(client); var key = await SetupKey(client);
        var enrolledCode = Code(key);
        string[] oldCodes;
        using (var enrolled = await Submit(client, enrolledCode)) oldCodes = RecoveryCodes(await enrolled.Content.ReadAsStringAsync());
        Assert.Equal(10, oldCodes.Length);
        var oldCookies = CopyCookies(jar, client.BaseAddress!, client.BaseAddress!);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            foreach (var code in oldCodes) Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(user, code)).Succeeded);
            Assert.Equal(0, await users.CountRecoveryCodesAsync(user));
        }
        var html = await IsolatedSaasHost.PageAsync(client, "/Platform/RecoveryCodes");
        Assert.Contains("id=\"recovery-remaining\">0</strong>", html);
        var regenerationCode = Code(key, 1);
        using (var wrong = await RegenerateCodes(client, "WrongPassword123!", regenerationCode))
        { Assert.Equal(HttpStatusCode.OK, wrong.StatusCode); Assert.Empty(RecoveryCodes(await wrong.Content.ReadAsStringAsync())); }
        using (var replay = await RegenerateCodes(client, IsolatedSaasHost.Password, enrolledCode))
        { Assert.Equal(HttpStatusCode.OK, replay.StatusCode); Assert.Empty(RecoveryCodes(await replay.Content.ReadAsStringAsync())); }
        string[] newCodes;
        using (var regenerated = await RegenerateCodes(client, IsolatedSaasHost.Password, regenerationCode))
        {
            Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode); Assert.True(regenerated.Headers.CacheControl?.NoStore);
            var body = await regenerated.Content.ReadAsStringAsync(); newCodes = RecoveryCodes(body);
            Assert.Equal(10, newCodes.Length); Assert.DoesNotContain(IsolatedSaasHost.Password, body);
            Assert.All(newCodes, code => Assert.DoesNotContain(code, oldCodes));
        }
        await IsolatedSaasHost.PageAsync(client, "/Platform");
        using var oldSession = host.Client(IsolatedSaasHost.PlatformHost, oldCookies);
        using (var rejected = await oldSession.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        html = await IsolatedSaasHost.PageAsync(client, "/Platform/RecoveryCodes");
        Assert.Contains("id=\"recovery-remaining\">10</strong>", html); Assert.All(newCodes, code => Assert.DoesNotContain(code, html));
        using (var replay = await RegenerateCodes(client, IsolatedSaasHost.Password, regenerationCode))
            Assert.Empty(RecoveryCodes(await replay.Content.ReadAsStringAsync()));
        using var anonymous = host.Client(IsolatedSaasHost.PlatformHost);
        using (var rejected = await anonymous.GetAsync("/Platform/RecoveryCodes")) Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task LastRecoveryCodeReplacesLostDeviceAndGeneratesTenCodesOnlyAfterNewDeviceConfirmation()
    {
        await using var host = await IsolatedSaasHost.StartAsync(); using var original = host.Client(IsolatedSaasHost.PlatformHost);
        await Begin(original); var oldKey = await SetupKey(original); string[] codes;
        using (var enrolled = await Submit(original, Code(oldKey))) codes = RecoveryCodes(await enrolled.Content.ReadAsStringAsync());
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(); var user = (await users.FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            foreach (var code in codes[..^1]) Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(user, code)).Succeeded);
            Assert.Equal(1, await users.CountRecoveryCodesAsync(user));
        }
        using var replacement = host.Client(IsolatedSaasHost.PlatformHost); await Begin(replacement);
        using (var recovered = await Submit(replacement, codes[^1], recovery: true)) Assert.Equal(HttpStatusCode.Redirect, recovered.StatusCode);
        using (var noAccess = await replacement.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, noAccess.StatusCode);
        var newKey = await SetupKey(replacement); Assert.NotEqual(oldKey, newKey);
        using (var confirmed = await Submit(replacement, Code(newKey)))
        {
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode); var newCodes = RecoveryCodes(await confirmed.Content.ReadAsStringAsync());
            Assert.Equal(10, newCodes.Length); Assert.All(codes, code => Assert.DoesNotContain(code, newCodes));
        }
        await IsolatedSaasHost.PageAsync(replacement, "/Platform");
        using (var revoked = await original.GetAsync("/Platform")) Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
    }

    private static Task<HttpResponseMessage> RegenerateCodes(HttpClient client, string password, string code) =>
        IsolatedSaasHost.PostAsync(client, "/Platform/RecoveryCodes", "/Platform/RecoveryCodes", new() { ["password"] = password, ["code"] = code });

    private static async Task Begin(HttpClient client, string? returnUrl = null)
    {
        using var response = await IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login" +
            (returnUrl == null ? "" : "?returnUrl=" + Uri.EscapeDataString(returnUrl)), new()
            { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = IsolatedSaasHost.Password });
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/Platform/TwoFactor", response.Headers.Location?.OriginalString);
        Assert.DoesNotContain(response.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies : [], c => c.StartsWith("IVA.Tenant.Identity="));
    }

    private static async Task<string> SetupKey(HttpClient client)
    {
        using var response = await client.GetAsync(IsolatedSaasHost.TwoFactorPath(client));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var match = Regex.Match(await response.Content.ReadAsStringAsync(), "<code id=\"setup-key\">([A-Z2-7]+)</code>");
        Assert.True(match.Success);
        return match.Groups[1].Value;
    }
    private static string Code(string key, int offset = 0) => MfaTestCodes.At(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30 + offset);
    private static Task<HttpResponseMessage> Submit(HttpClient client, string code, bool recovery = false) => IsolatedSaasHost.PostAsync(client,
        IsolatedSaasHost.TwoFactorPath(client), IsolatedSaasHost.TwoFactorPath(client), new() { ["code"] = code, ["recovery"] = recovery.ToString() });
    private static string[] RecoveryCodes(string html) => Regex.Matches(html, "<li><code>([^<]+)</code></li>").Select(m => m.Groups[1].Value).ToArray();
    private static FormUrlEncodedContent Form(string code, string csrf) => new(new Dictionary<string, string>
        { ["code"] = code, ["__RequestVerificationToken"] = csrf });
    private static CookieContainer CopyCookies(CookieContainer source, Uri origin, Uri target)
    {
        var result = new CookieContainer();
        foreach (Cookie cookie in source.GetCookies(origin)) result.Add(target, new Cookie(cookie.Name, cookie.Value, "/"));
        return result;
    }
    private static async Task AddHotel(IsolatedSaasHost host, bool membership = false)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var id = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = id, Slug = "hotel-mfa", Name = "Synthetic MFA Hotel", IsActive = true,
            Domains = [new TenantDomain { Host = "hotel-mfa.acceptance.localhost", IsPrimary = true, VerifiedAt = DateTime.UtcNow }] });
        if (membership) db.TenantMemberships.Add(new TenantMembership { TenantId = id,
            UserId = (await db.Users.SingleAsync()).Id, Role = TenantRole.Owner, IsActive = true });
        await db.SaveChangesAsync();
    }
}
