extern alias WebHost;

using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PasswordPolicyTests
{
    private const string Eleven = "Abcdefgh12!";
    private const string Twelve = "Abcdefghi12!";
    private const string Old = "Old123!";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CreateChangeAndResetEnforceBoundaryWithoutMutatingRejectedPasswordOrStamp()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = new ApplicationUser { UserName = "boundary@example.test", Email = "boundary@example.test", FullName = "Synthetic Boundary" };
        AssertLengthFailure(await users.CreateAsync(user, Eleven));
        Assert.False(await db.Users.AnyAsync(u => u.Email == user.Email));
        Assert.True((await users.CreateAsync(user, Twelve)).Succeeded);
        var hash = user.PasswordHash;
        var stamp = user.SecurityStamp;
        AssertLengthFailure(await users.ChangePasswordAsync(user, Twelve, Eleven));
        Assert.Equal(hash, (await users.FindByIdAsync(user.Id))!.PasswordHash);
        Assert.Equal(stamp, user.SecurityStamp);
        var token = await users.GeneratePasswordResetTokenAsync(user);
        AssertLengthFailure(await users.ResetPasswordAsync(user, token, Eleven));
        Assert.Equal(hash, (await users.FindByIdAsync(user.Id))!.PasswordHash);
        Assert.Equal(stamp, user.SecurityStamp);
        Assert.True((await users.ChangePasswordAsync(user, Twelve, "Bcdefghij23!")).Succeeded);
        Assert.NotEqual(stamp, user.SecurityStamp);
        token = await users.GeneratePasswordResetTokenAsync(user);
        Assert.True((await users.ResetPasswordAsync(user, token, Twelve)).Succeeded);
        Assert.True(await users.CheckPasswordAsync(user, Twelve));
        Assert.False((await users.ResetPasswordAsync(user, token, "Cdefghijk34!")).Succeeded);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("abcdefghij1!", "PasswordRequiresUpper")]
    [InlineData("ABCDEFGHIJ1!", "PasswordRequiresLower")]
    [InlineData("Abcdefghijk!", "PasswordRequiresDigit")]
    public async Task TwelveCharactersKeepExistingComplexityRules(string password, string error)
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(
            new ApplicationUser { UserName = "complexity@example.test", Email = "complexity@example.test", FullName = "Synthetic" }, password);
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, e => e.Code == error);
    }

    [Theory]
    [InlineData(Eleven, false)]
    [InlineData(Twelve, true)]
    public void SingleTenantSetupModelUsesTheSameLengthBoundary(string password, bool valid)
    {
        var model = new WebHost::IVA.HotelManagement.Web.Models.Setup.SetupAccountModel();
        var context = new ValidationContext(model) { MemberName = nameof(model.AdminPassword) };
        Assert.Equal(valid, Validator.TryValidateProperty(password, context, new List<ValidationResult>()));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PlatformOnboardingRejectsElevenAtomicallyAndLinksExistingShortHashWithBlankPassword()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        Assert.Contains("minlength=\"12\"", await IsolatedSaasHost.PageAsync(platform, "/Platform/New"));
        // 22.11.2026 Post/Redirect/Get: the refusal returns to GET /Platform/New with the typed values, never the password.
        using (var rejected = await CreateHotel(platform, "boundary-a", "owner@example.test", Eleven))
        {
            Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
            Assert.Equal("/Platform/New", rejected.Headers.Location?.OriginalString);
            var kept = await IsolatedSaasHost.PageAsync(platform, "/Platform/New");
            Assert.Contains("value=\"boundary-a\"", kept);
            Assert.Contains("value=\"owner@example.test\"", kept);
            Assert.DoesNotContain(Eleven, kept);
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await db.Tenants.ToListAsync());
            Assert.Empty(await db.TenantMemberships.ToListAsync());
            Assert.False(await db.Users.AnyAsync(u => u.Email == "owner@example.test"));
        }
        using (var accepted = await CreateHotel(platform, "boundary-a", "owner@example.test", Twelve))
        {
            Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
            Assert.EndsWith("#adres", accepted.Headers.Location?.OriginalString);
        }
        var legacy = await PutHistoricalHash(host, "owner@example.test");
        // An existing account is not linked silently: the first submit shows its hotels and asks for confirmation.
        using (var warned = await CreateHotel(platform, "boundary-b", "owner@example.test", ""))
        {
            Assert.Equal(HttpStatusCode.Redirect, warned.StatusCode);
            Assert.Equal("/Platform/New", warned.Headers.Location?.OriginalString);
            var page = await IsolatedSaasHost.PageAsync(platform, "/Platform/New");
            Assert.Contains("Bu e-posta zaten kayıtlı", page);
            Assert.Contains("name=\"linkExisting\"", page);
        }
        using (var linked = await CreateHotel(platform, "boundary-b", "owner@example.test", "", confirmLink: true))
            Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        await using var verify = host.Services.CreateAsyncScope();
        var users = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByEmailAsync("owner@example.test"))!;
        Assert.Equal(legacy, user.PasswordHash);
        Assert.True(await users.CheckPasswordAsync(user, Old));
        Assert.Equal(2, await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantMemberships.CountAsync(m => m.UserId == user.Id));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task HotelPersonnelRejectsElevenAndPreservesSharedAccountOnBlankPasswordLink()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var onboarding = scope.ServiceProvider.GetRequiredService<TenantOnboardingService>();
            var hotel = (await onboarding.CreateAsync("password-hotel", "Synthetic", "hotel@example.test", IsolatedSaasHost.Password, "Owner")).Tenant;
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            var domain = await catalog.AddDomainAsync(hotel.Id, "password-hotel.localhost");
            await catalog.VerifyDomainAsync(hotel.Id, domain.Id);
            await catalog.SetActiveAsync(hotel.Id, true);
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await users.CreateAsync(new ApplicationUser { UserName = "shared@example.test", Email = "shared@example.test", FullName = "Shared" }, Twelve)).Succeeded);
        }
        var legacy = await PutHistoricalHash(host, "shared@example.test");
        using var client = host.Client("password-hotel.localhost");
        await IsolatedSaasHost.LoginAsync(client, "hotel@example.test");
        using (var setup = await SetupWizardDriver.CompleteAsync(client, new SetupWizardDriver.Options
        {
            BusinessName = "Synthetic", ContactEmail = "hotel@example.test", FinishMode = "panel"
        })) Assert.Equal(HttpStatusCode.Redirect, setup.StatusCode);
        Assert.Contains("minlength=\"12\"", await IsolatedSaasHost.PageAsync(client, "/Admin/Personnel"));
        using (var rejected = await Personnel(client, "staff@example.test", Eleven)) Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.AnyAsync(u => u.Email == "staff@example.test"));
        using (var accepted = await Personnel(client, "staff@example.test", Twelve)) Assert.Equal(HttpStatusCode.Redirect, accepted.StatusCode);
        using (var linked = await Personnel(client, "shared@example.test", "", true)) Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        await using var verify = host.Services.CreateAsyncScope();
        var usersVerify = verify.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(await usersVerify.CheckPasswordAsync((await usersVerify.FindByEmailAsync("staff@example.test"))!, Twelve));
        Assert.Equal(legacy, (await usersVerify.FindByEmailAsync("shared@example.test"))!.PasswordHash);
        Assert.Equal(3, await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantMemberships.CountAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task HistoricalShortPasswordCanEnterMfaAndChangeRefreshesProofWhileRevokingCopiedOldSession()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var originalHash = await PutHistoricalHash(host, IsolatedSaasHost.PlatformEmail);
        var jar = new CookieContainer();
        using var client = host.Client(IsolatedSaasHost.PlatformHost, jar);
        using (var login = await Login(client, Old)) Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var page = await IsolatedSaasHost.PageAsync(client, "/Platform/TwoFactor");
        var key = Regex.Match(page, "<code id=\"setup-key\">([A-Z2-7]+)</code>").Groups[1].Value;
        Assert.NotEmpty(key);
        using (var enrolled = await IsolatedSaasHost.PostAsync(client, "/Platform/TwoFactor", "/Platform/TwoFactor", new()
            { ["code"] = MfaTestCodes.At(key, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) })) Assert.Equal(HttpStatusCode.OK, enrolled.StatusCode);
        var oldCookie = jar.GetCookieHeader(client.BaseAddress!);
        var changePage = await IsolatedSaasHost.PageAsync(client, "/Platform/ChangePassword");
        Assert.Matches("name=\"newPassword\"[^>]*minlength=\"12\"", changePage);
        Assert.DoesNotMatch("name=\"currentPassword\"[^>]*minlength=", changePage);
        using (var csrf = await client.PostAsync("/Platform/ChangePassword", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["currentPassword"] = Old, ["newPassword"] = Twelve, ["confirmPassword"] = Twelve }))) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        using (var rejected = await Change(client, Old, Eleven)) Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
            Assert.Equal(originalHash, (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.PasswordHash);
        using (var changed = await Change(client, Old, Twelve)) Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        await IsolatedSaasHost.PageAsync(client, "/Platform"); // RefreshSignIn must preserve trusted amr=mfa.
        using var copied = host.Client(IsolatedSaasHost.PlatformHost);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/Platform");
        request.Headers.Add("Cookie", oldCookie);
        using (var revoked = await copied.SendAsync(request)) Assert.Equal(HttpStatusCode.Redirect, revoked.StatusCode);
        using var fresh = host.Client(IsolatedSaasHost.PlatformHost);
        using (var oldLogin = await Login(fresh, Old)) Assert.Equal(HttpStatusCode.OK, oldLogin.StatusCode);
        using (var newLogin = await Login(fresh, Twelve))
        {
            Assert.Equal(HttpStatusCode.Redirect, newLogin.StatusCode);
            Assert.Equal("/Platform/TwoFactor", newLogin.Headers.Location?.OriginalString);
        }
        using var stillNeedsMfa = await fresh.GetAsync("/Platform");
        Assert.Equal(HttpStatusCode.Redirect, stillNeedsMfa.StatusCode);
    }

    private static void AssertLengthFailure(IdentityResult result)
    { Assert.False(result.Succeeded); Assert.Contains(result.Errors, e => e.Code == "PasswordTooShort"); }

    // Represents an already stored Identity hash from the six-character era; never a product creation path.
    private static async Task<string> PutHistoricalHash(IsolatedSaasHost host, string email)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == email);
        user.PasswordHash = new PasswordHasher<ApplicationUser>().HashPassword(user, Old);
        await db.SaveChangesAsync();
        return user.PasswordHash;
    }

    private static Task<HttpResponseMessage> CreateHotel(HttpClient client, string slug, string email, string password, bool confirmLink = false)
    {
        var form = new Dictionary<string, string>
        { ["slug"] = slug, ["name"] = "Synthetic", ["ownerEmail"] = email, ["ownerFullName"] = "Synthetic", ["ownerPassword"] = password, ["kind"] = "live" };
        if (confirmLink) { form["linkExisting"] = "true"; form["confirmedEmail"] = email; }
        return IsolatedSaasHost.PostAsync(client, "/Platform/New", "/Platform/Create", form);
    }
    private static Task<HttpResponseMessage> Personnel(HttpClient client, string email, string password, bool link = false) =>
        IsolatedSaasHost.PostAsync(client, "/Admin/Personnel", "/Admin/Personnel/Add", new()
        { ["FullName"] = "Synthetic Staff", ["Email"] = email, ["NewPassword"] = password, ["Role"] = "Staff", ["LinkExistingAccount"] = link.ToString() });
    private static Task<HttpResponseMessage> Login(HttpClient client, string password) =>
        IsolatedSaasHost.PostAsync(client, "/Platform/Login", "/Platform/Login", new() { ["Email"] = IsolatedSaasHost.PlatformEmail, ["Password"] = password });
    private static Task<HttpResponseMessage> Change(HttpClient client, string current, string password) =>
        IsolatedSaasHost.PostAsync(client, "/Platform/ChangePassword", "/Platform/ChangePassword", new()
        { ["currentPassword"] = current, ["newPassword"] = password, ["confirmPassword"] = password });
}
