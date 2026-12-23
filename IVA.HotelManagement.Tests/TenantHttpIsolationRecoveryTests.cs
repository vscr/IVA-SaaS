extern alias WebHost;
using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using RecoveryController = WebHost::IVA.HotelManagement.Web.Controllers.TenantAccountRecoveryController;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task HotelPasswordRecoveryIsHostBoundSingleUseAndImmediatelyRevokesAllOldSessions()
    {
        var mail = new RecoveryMail();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => s.Replace(ServiceDescriptor.Singleton<IEmailService>(mail)));
        var a = await HotelAsync(host, "recovery-a"); var b = await HotelAsync(host, "recovery-b");
        await AddRecoveryMembership(host, b, a.OwnerId);
        using var first = host.Client(a.Host); using var second = host.Client(a.Host);
        using var otherHost = host.Client(b.Host); using var independent = host.Client(b.Host);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        foreach (var client in new[] { first, second, otherHost }) await IsolatedSaasHost.LoginAsync(client, a.Email);
        await IsolatedSaasHost.LoginAsync(independent, b.Email);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        using var anonymous = host.Client(a.Host); using var foreign = host.Client(b.Host);
        var known = await RequestRecovery(anonymous, a.Email);
        var unknown = await RequestRecovery(anonymous, "unknown@example.test");
        Assert.Equal(known, unknown); Assert.Single(mail.Messages);
        var message = mail.Messages.Single(); Assert.Equal(a.Email, message.To);
        var (uri, code) = RecoveryLink(message.Body);
        Assert.Equal(a.Host, uri.Host); Assert.Equal("/Admin/ResetPassword", uri.AbsolutePath); Assert.Equal("", uri.Query); Assert.StartsWith("#code=", uri.Fragment);
        Assert.DoesNotContain(code, await IsolatedSaasHost.PageAsync(anonymous, "/Admin/ResetPassword"));
        using (var crossHost = await ResetRecovery(foreign, code, "RecoveryNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await crossHost.Content.ReadAsStringAsync()));
        using (var weak = await ResetRecovery(anonymous, code, "short"))
        {
            var html = WebUtility.HtmlDecode(await weak.Content.ReadAsStringAsync());
            Assert.Contains("Şifre en az 12 karakter olmalıdır.", html);
            Assert.DoesNotContain("value=\"short\"", html);
        }
        await IsolatedSaasHost.PageAsync(first, "/Admin/Dashboard");
        const string changed = "RecoveryNew123!";
        using (var reset = await ResetRecovery(anonymous, code, changed))
        {
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode); Assert.True(reset.Headers.CacheControl?.NoStore);
            Assert.Equal("no-referrer", reset.Headers.GetValues("Referrer-Policy").Single());
            var html = WebUtility.HtmlDecode(await reset.Content.ReadAsStringAsync());
            Assert.Contains("Şifreniz yenilendi", html); Assert.DoesNotContain(changed, html); Assert.DoesNotContain(code, html);
        }
        // No forced SecurityStampValidatorOptions: each original cookie fails its very next request.
        foreach (var client in new[] { first, second, otherHost })
        { using var old = await client.GetAsync("/Admin/Dashboard"); AssertLoginChallenge(old); }
        await IsolatedSaasHost.PageAsync(independent, "/Admin/Dashboard"); await IsolatedSaasHost.PageAsync(platform, "/Platform");
        using (var replay = await ResetRecovery(anonymous, code, "AnotherNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await replay.Content.ReadAsStringAsync()));
        using (var oldPassword = await IsolatedSaasHost.PostAsync(first, "/Admin/Login", "/Admin/Login", new()
            { ["Email"] = a.Email, ["Password"] = IsolatedSaasHost.Password })) Assert.Equal(HttpStatusCode.OK, oldPassword.StatusCode);
        using (var fresh = await IsolatedSaasHost.PostAsync(first, "/Admin/Login", "/Admin/Login", new()
            { ["Email"] = a.Email, ["Password"] = changed })) Assert.Equal(HttpStatusCode.Redirect, fresh.StatusCode);
        await IsolatedSaasHost.PageAsync(first, "/Admin/Dashboard");
        await using var verify = host.Services.CreateAsyncScope(); var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Empty(await db.Reservations.IgnoreQueryFilters().ToListAsync()); Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RecoveryExpiryTamperingAndMembershipRevocationNeverChangePassword()
    {
        var mail = new RecoveryMail(); var clock = new RecoveryClock();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s =>
        { s.Replace(ServiceDescriptor.Singleton<IEmailService>(mail)); s.AddSingleton<TimeProvider>(clock); });
        var a = await HotelAsync(host, "recovery-expiry"); using var client = host.Client(a.Host);
        await RequestRecovery(client, a.Email); var (_, expired) = RecoveryLink(mail.Messages.Last().Body);
        clock.Now = clock.Now.AddMinutes(30);
        using (var denied = await ResetRecovery(client, expired, "ExpiredNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        await RequestRecovery(client, a.Email); var (_, current) = RecoveryLink(mail.Messages.Last().Body);
        using (var denied = await ResetRecovery(client, "bad" + current, "TamperedNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        await MembershipAsync(host, a, TenantRole.Owner, false);
        using (var denied = await ResetRecovery(client, current, "DisabledNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        await RequestRecovery(client, a.Email); Assert.Equal(2, mail.Messages.Count);
        await MembershipAsync(host, a, (TenantRole)99, true);
        using (var denied = await ResetRecovery(client, current, "InvalidRoleNew123!"))
            Assert.Contains(RecoveryController.InvalidLink, WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        await using var scope = host.Services.CreateAsyncScope(); var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        Assert.True(await users.CheckPasswordAsync((await users.FindByIdAsync(a.OwnerId))!, IsolatedSaasHost.Password));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ConcurrentRecoveryConsumptionAllowsOnlyOnePasswordAndPlatformOwnerCannotUseHotelRecovery()
    {
        var mail = new RecoveryMail();
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: s => s.Replace(ServiceDescriptor.Singleton<IEmailService>(mail)));
        var a = await HotelAsync(host, "recovery-once"); using var client = host.Client(a.Host);
        await AddRecoveryMembership(host, a, await PlatformRecoveryUserId(host));
        await RequestRecovery(client, IsolatedSaasHost.PlatformEmail); Assert.Empty(mail.Messages);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync("/Admin/ForgotPassword")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync("/Admin/ForgotPassword")).StatusCode);
        await RequestRecovery(client, a.Email); var (_, code) = RecoveryLink(mail.Messages.Single().Body);
        using var parallel = host.Client(a.Host);
        var results = await Task.WhenAll(ResetRecovery(client, code, "ConcurrentOne123!"), ResetRecovery(parallel, code, "ConcurrentTwo123!"));
        var bodies = new List<string>(); foreach (var result in results)
        { using (result) { Assert.Equal(HttpStatusCode.OK, result.StatusCode); bodies.Add(WebUtility.HtmlDecode(await result.Content.ReadAsStringAsync())); } }
        Assert.Single(bodies.Where(b => b.Contains("Şifreniz yenilendi")));
        Assert.Single(bodies.Where(b => b.Contains(RecoveryController.InvalidLink)));
        await using var scope = host.Services.CreateAsyncScope(); var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(a.OwnerId))!;
        Assert.NotEqual(await users.CheckPasswordAsync(user, "ConcurrentOne123!"), await users.CheckPasswordAsync(user, "ConcurrentTwo123!"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RoleChangesInvalidateOldCookiesAndForgedWritesBeforeTheNextRequestWhileOtherHotelStaysOpen()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "revoke-a"); var b = await HotelAsync(host, "revoke-b"); await AddRecoveryMembership(host, b, a.OwnerId);
        using var first = host.Client(a.Host); using var second = host.Client(a.Host); using var other = host.Client(b.Host);
        foreach (var client in new[] { first, second, other }) await IsolatedSaasHost.LoginAsync(client, a.Email);
        var csrf = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(second, $"/Admin/RoomManagement/Edit/{a.Room}"), "__RequestVerificationToken");
        // Both map to Admin, but Owner -> Administrator must still invalidate the original role ticket.
        await MembershipAsync(host, a, TenantRole.Administrator, true);
        using (var rejected = await first.GetAsync("/Admin/Dashboard")) AssertLoginChallenge(rejected);
        using (var rejected = await second.PostAsync($"/Admin/RoomManagement/Edit/{a.Room}", new FormUrlEncodedContent(new Dictionary<string,string>
            { ["__RequestVerificationToken"] = csrf, ["Id"] = a.Room.ToString(), ["Name"] = "Forged change", ["BasePrice"] = "1" }))) AssertLoginChallenge(rejected);
        await IsolatedSaasHost.PageAsync(other, "/Admin/Dashboard");
        await IsolatedSaasHost.LoginAsync(first, a.Email); await IsolatedSaasHost.PageAsync(first, "/Admin/Dashboard");
        await MembershipAsync(host, a, TenantRole.Staff, true);
        using (var rejected = await first.GetAsync("/Admin/Calendar")) AssertLoginChallenge(rejected);
        await IsolatedSaasHost.LoginAsync(first, a.Email); await IsolatedSaasHost.PageAsync(first, "/Admin/Calendar");
        await MembershipAsync(host, a, TenantRole.Staff, false);
        using (var rejected = await first.GetAsync("/Admin/Calendar")) AssertLoginChallenge(rejected);
        await IsolatedSaasHost.PageAsync(other, "/Admin/Dashboard");
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = await db.Rooms.IgnoreQueryFilters().SingleAsync(r => r.Id == a.Room);
        Assert.Equal("Synthetic revoke-a", room.Name); Assert.Equal(1000, room.BasePrice);
    }

    private static async Task<string> RequestRecovery(HttpClient client, string address)
    {
        using var response = await IsolatedSaasHost.PostAsync(client, "/Admin/ForgotPassword", "/Admin/ForgotPassword", new() { ["Email"] = address });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl?.NoStore);
        var body = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()); Assert.Contains(RecoveryController.Confirmation, body); return body;
    }
    private static Task<HttpResponseMessage> ResetRecovery(HttpClient client, string code, string password) =>
        IsolatedSaasHost.PostAsync(client, "/Admin/ResetPassword", "/Admin/ResetPassword", new()
        { ["Code"] = code, ["Password"] = password, ["ConfirmPassword"] = password });
    private static (Uri Uri, string Code) RecoveryLink(string body)
    {
        var match = Regex.Match(body, "href=\"([^\"]+)\""); Assert.True(match.Success);
        var uri = new Uri(WebUtility.HtmlDecode(match.Groups[1].Value));
        return (uri, Uri.UnescapeDataString(uri.Fragment["#code=".Length..]));
    }
    private static async Task AddRecoveryMembership(IsolatedSaasHost host, Hotel hotel, string userId)
    {
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.TenantMemberships.Add(new() { TenantId = hotel.Id, UserId = userId, Role = TenantRole.Administrator }); await db.SaveChangesAsync();
    }
    private static async Task<string> PlatformRecoveryUserId(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!.Id;
    }
    private sealed class RecoveryMail : IEmailService
    {
        public readonly ConcurrentQueue<(string To, string Body)> Messages = new();
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        { Messages.Enqueue((toEmail, htmlBody)); return Task.FromResult<(bool,string?)>((true,null)); }
    }
    private sealed class RecoveryClock : TimeProvider
    { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
}
