using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyAuthenticationHttpBootstrapResetAndCrossTenantCookies()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-auth-a"); var b = await HotelAsync(host, "agency-auth-b");
        await EnableAgencyAsync(host, a); await EnableAgencyAsync(host, b);
        var aa = await SeedAgencyAsync(host, a, "Synthetic A", "0000000033", 700, false);
        var ba = await SeedAgencyAsync(host, b, "Synthetic B", "0000000033", 900, false);
        var user = await AgencyAgentAsync(host, a, aa.Id); var foreign = await AgencyAgentAsync(host, b, ba.Id);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.AgencyUsers.SingleAsync()).PasswordHash = null; await db.SaveChangesAsync();
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var edit = $"/Admin/Agency?id={aa.Id}&tab=kullanici"; // Acente A-a: çekmece (POST adresleri aynı)
        Assert.Contains("Şifre tanımlanmalı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, edit)));
        var jar = new CookieContainer(); using var portal = host.Client(a.Host, jar); using var other = host.Client(b.Host);
        using (var phoneOnly = await AgencyLoginAsync(portal, user.Phone, null)) Assert.Equal(HttpStatusCode.OK, phoneOnly.StatusCode);
        using (var legacy = await AgencyLoginAsync(portal, user.Phone, IsolatedSaasHost.Password)) Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        using (var noCsrf = await owner.PostAsync("/Admin/Agency/SetPassword", new FormUrlEncodedContent(new Dictionary<string,string>
            { ["agencyId"] = aa.Id.ToString(), ["userId"] = user.Id.ToString(), ["password"] = IsolatedSaasHost.Password }))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        const string password = "NewSyntheticPassword456!";
        using (var denied = await AgencyAdminAction(host, owner, edit, "SetPassword", ba.Id, foreign.Id, password)) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode); // başka otelin acentesi
        Assert.Equal(foreign.PasswordHash, (await AgencyAgentAsync(host, b, ba.Id)).PasswordHash);
        using (var reset = await AgencyAdminAction(host, owner, edit, "SetPassword", aa.Id, user.Id, password)) Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        using (var login = await AgencyLoginAsync(portal, user.Phone, password))
        {
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(".HotelManagement.AgencyAuth="));
            Assert.Contains("path=/Agency", cookie); Assert.Contains("httponly", cookie.ToLowerInvariant()); Assert.Contains("samesite=lax", cookie.ToLowerInvariant());
        }
        await IsolatedSaasHost.PageAsync(portal, "/Agency");
        var ticket = jar.GetCookieHeader(new Uri(portal.BaseAddress!, "/Agency"));
        using (var copied = new HttpRequestMessage(HttpMethod.Get, "/Agency"))
        { copied.Headers.Add("Cookie", ticket); using var denied = await other.SendAsync(copied); AssertAgencyLogin(denied); }
        using (var wrongHotelPassword = await AgencyLoginAsync(other, user.Phone, password)) Assert.Equal(HttpStatusCode.OK, wrongHotelPassword.StatusCode);
        using (var correctHotel = await AgencyLoginAsync(other, user.Phone, IsolatedSaasHost.Password)) Assert.Equal(HttpStatusCode.Redirect, correctHotel.StatusCode);
        await IsolatedSaasHost.PageAsync(other, "/Agency");
        Assert.DoesNotContain(password, await IsolatedSaasHost.PageAsync(owner, edit));
        using (var reset = await AgencyAdminAction(host, owner, edit, "SetPassword", aa.Id, user.Id, "AnotherSynthetic789!")) Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        using (var revoked = await portal.GetAsync("/Agency")) AssertAgencyLogin(revoked);
        using (var replay = new HttpRequestMessage(HttpMethod.Get, $"/Agency/RoomDetail/{a.Room}"))
        { replay.Headers.Add("Cookie", ticket); using var client = host.Client(a.Host); using var rejected = await client.SendAsync(replay); Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode); }
        await IsolatedSaasHost.PageAsync(other, "/Agency");
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.PostAsync("/Admin/Agency/SetPassword", new FormUrlEncodedContent(new Dictionary<string,string>
            { ["agencyId"] = aa.Id.ToString(), ["userId"] = user.Id.ToString(), ["password"] = password })))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyAuthenticationHttpRevocationDeactivationDeletionAndLogoutInvalidateReplays()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-revoke"); await EnableAgencyAsync(host, a);
        var agency = await SeedAgencyAsync(host, a, "Synthetic", "0000000044", 700, false);
        var user = await AgencyAgentAsync(host, a, agency.Id);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email); var edit = $"/Admin/Agency?id={agency.Id}"; var editAction = $"/Admin/Agency/Edit/{agency.Id}";
        var jar = new CookieContainer(); using var portal = host.Client(a.Host, jar);
        foreach (var change in new[] { "RevokeSessions", "Logout", "Deactivate", "RemoveUser" })
        {
            using (var login = await AgencyLoginAsync(portal, user.Phone, IsolatedSaasHost.Password)) Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            var cookie = jar.GetCookieHeader(new Uri(portal.BaseAddress!, "/Agency"));
            if (change == "Logout") { using var exited = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Logout", new()); AssertAgencyLogin(exited); }
            else if (change == "Deactivate")
            {
                foreach (var active in new[] { false, true })
                { using var changed = await IsolatedSaasHost.PostAsync(owner, edit, editAction, new() { ["Name"] = "Synthetic", ["IsActive"] = active.ToString() }); Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode); }
            }
            else { using var changed = await AgencyAdminAction(host, owner, edit, change, agency.Id, user.Id); Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode); }
            using var replay = host.Client(a.Host);
            foreach (var path in new[] { "/Agency", $"/Agency/RoomDetail/{a.Room}" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path); request.Headers.Add("Cookie", cookie); using var denied = await replay.SendAsync(request);
                if (path == "/Agency") AssertAgencyLogin(denied); else Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            }
        }
        await using var scope = host.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Empty(await db.Reservations.ToListAsync()); Assert.Empty(await db.PaymentEntries.ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyAuthenticationHttpTicketExpiresWithoutRenewalAndIdentityCookieCannotReplaceIt()
    {
        var clock = new AgencyClock(DateTimeOffset.UtcNow);
        await using var host = await IsolatedSaasHost.StartAsync(configureServices: services =>
        { services.AddSingleton<TimeProvider>(clock); services.Configure<CookieAuthenticationOptions>(AgencyPortalSession.Scheme, o => o.TimeProvider = clock); });
        var a = await HotelAsync(host, "agency-expiry"); await EnableAgencyAsync(host, a);
        await SeedAgencyAsync(host, a, "Synthetic", "0000000055", 700, false);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using (var denied = await owner.GetAsync("/Agency")) AssertAgencyLogin(denied);
        using var portal = host.Client(a.Host);
        using (var logged = await AgencyLoginAsync(portal, "0000000055", IsolatedSaasHost.Password)) Assert.Equal(HttpStatusCode.Redirect, logged.StatusCode);
        clock.Now = clock.Now.AddHours(7); using (var valid = await portal.GetAsync("/Agency"))
        { Assert.Equal(HttpStatusCode.OK, valid.StatusCode); Assert.False(valid.Headers.TryGetValues("Set-Cookie", out var renewed) && renewed.Any(v => v.StartsWith(".HotelManagement.AgencyAuth="))); }
        clock.Now = clock.Now.AddHours(1).AddSeconds(1); using (var expired = await portal.GetAsync("/Agency")) AssertAgencyLogin(expired);
        await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard");
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyAuthenticationHttpLoginEndpointEnforcesIpLimitAndIgnoresForgedCloudflareHeader()
    {
        await using var host = await IsolatedSaasHost.StartAsync(); var a = await HotelAsync(host, "agency-ip-limit"); await EnableAgencyAsync(host, a);
        using var client = host.Client(a.Host); var html = await IsolatedSaasHost.PageAsync(client, "/Agency/Login");
        for (var i = 0; i <= 10; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Agency/Login")
            { Content = new FormUrlEncodedContent(new Dictionary<string,string> { ["phone"] = "unknown", ["password"] = "wrong", ["__RequestVerificationToken"] = IsolatedSaasHost.Input(html, "__RequestVerificationToken") }) };
            request.Headers.Add("CF-Connecting-IP", "198.51.100." + (i + 1)); using var response = await client.SendAsync(request);
            Assert.Equal(i < 10 ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, response.StatusCode);
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email); await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard");
    }

    private static Task<HttpResponseMessage> AgencyLoginAsync(HttpClient client, string phone, string? password) =>
        IsolatedSaasHost.PostAsync(client, "/Agency/Login", "/Agency/Login", new() { ["phone"] = phone, ["password"] = password ?? "" });
    private static Task<HttpResponseMessage> AgencyAdminAction(IsolatedSaasHost host, HttpClient owner, string edit, string action, int agency, int user, string password = "") =>
        IsolatedSaasHost.PostAsync(owner, edit, "/Admin/Agency/" + action, new() { ["agencyId"] = agency.ToString(), ["userId"] = user.ToString(), ["password"] = password });
    private static async Task<AgencyUser> AgencyAgentAsync(IsolatedSaasHost host, Hotel hotel, int agency)
    {
        await using var scope = host.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().AgencyUsers.AsNoTracking().SingleAsync(u => u.AgencyId == agency);
    }
    private sealed class AgencyClock(DateTimeOffset now) : TimeProvider
    { public DateTimeOffset Now = now; public override DateTimeOffset GetUtcNow() => Now; }
}
