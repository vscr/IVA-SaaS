using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string AdminManifestUrl = "/admin.webmanifest";
    private static async Task SetAdminBrand(IsolatedSaasHost host, Hotel hotel, string? site, string? company)
    {
        await using var scope = host.Services.CreateAsyncScope(); await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
        await settings.SetValueAsync("site_name", site); await settings.SetValueAsync("legal_company_title", company);
        await settings.SetValueAsync("contact_email", "not-in-manifest@example.test");
    }
    private static void AdminNoStore(HttpResponseMessage response)
    {
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("CDN-Cache-Control")));
        Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cloudflare-CDN-Cache-Control")));
        Assert.False(response.Headers.Contains("Set-Cookie")); Assert.Null(response.Headers.ETag);
    }
    private static async Task<JsonObject> AdminManifest(HttpClient client, string brand)
    {
        using var response = await client.GetAsync(AdminManifestUrl); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/manifest+json", response.Content.Headers.ContentType!.MediaType); AdminNoStore(response);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(brand + " Admin", json["name"]!.GetValue<string>()); Assert.Equal(brand + " Admin", json["short_name"]!.GetValue<string>());
        Assert.Equal(brand + " yönetim paneli", json["description"]!.GetValue<string>());
        foreach (var shot in json["screenshots"]!.AsArray()) Assert.Equal(brand + " Yönetim Paneli", shot!["label"]!.GetValue<string>());
        Assert.DoesNotContain("not-in-manifest@example.test", json.ToJsonString());
        return json;
    }
    private static void AdminPageBrand(string html, string brand)
    {
        var title = WebUtility.HtmlDecode(Regex.Match(html, "<title>(.*?)</title>", RegexOptions.Singleline).Groups[1].Value);
        Assert.EndsWith(" - " + brand + " Admin", title);
        var apple = Regex.Match(html, "name=\"apple-mobile-web-app-title\" content=\"([^\"]*)\"");
        Assert.Equal(brand + " Admin", WebUtility.HtmlDecode(apple.Groups[1].Value));
        Assert.Contains("href=\"/admin.webmanifest\"", html);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminBrandingHttpConcurrentPublicManifestsAndPanelsStayOnTheirHotel()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "brand-a"); var b = await HotelAsync(host, "brand-b");
        await SetAdminBrand(host, a, "Çınar A", "Hidden A Company"); await SetAdminBrand(host, b, "Hotel Management", "Mavi B Şirketi");
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => AdminManifest(i % 2 == 0 ? ca : cb, i % 2 == 0 ? "Çınar A" : "Mavi B Şirketi")));
        Assert.DoesNotContain("Hidden A Company", responses[0].ToJsonString()); Assert.DoesNotContain("Mavi B", responses[0].ToJsonString());
        Assert.DoesNotContain("Çınar A", responses[1].ToJsonString());
        await IsolatedSaasHost.LoginAsync(ca, a.Email); await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var before = await RefundHttpDigest(host);
        AdminPageBrand(await IsolatedSaasHost.PageAsync(ca, "/Admin/Calendar"), "Çınar A"); AdminPageBrand(await IsolatedSaasHost.PageAsync(cb, "/Admin/Calendar"), "Mavi B Şirketi");
        await AdminManifest(ca, "Çınar A"); await AdminManifest(cb, "Mavi B Şirketi"); Assert.Equal(before, await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminBrandingHttpFallbackChangesAndMarkupAreConsistentAndSafelyEncoded()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "brand-fallback");
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        foreach (var (site, company, expected) in new[] {
            (" Site Brand ", "Legal", "Site Brand"), (" ", " Legal Name ", "Legal Name"),
            (" hotel MANAGEMENT ", "Company Name", "Company Name"), ("", "", "Synthetic brand-fallback"),
            ("\"><script>alert('brand')</script>& Çınar فندق", "Legal", "\"><script>alert('brand')</script>& Çınar فندق") })
        {
            await SetAdminBrand(host, a, site, company); var manifest = await AdminManifest(owner, expected);
            var html = await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"); AdminPageBrand(html, expected);
            Assert.DoesNotContain("<script>alert('brand')</script>", html); Assert.DoesNotContain("<script>", manifest.ToJsonString());
            var split = IVA.HotelManagement.Core.Helpers.SiteBranding.SplitForDisplay(expected);
            var sidebar = Regex.Match(html, "<div class=\"sidebar-brand\"[^>]*>(.*?)</div>", RegexOptions.Singleline).Groups[1].Value;
            Assert.Contains(split.First, WebUtility.HtmlDecode(sidebar));
            if (split.Second.Length > 0) Assert.Contains(split.Second, WebUtility.HtmlDecode(sidebar));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminBrandingHttpManifestPreservesInstallationIdentityAndHeadCannotReturnStaticTemplate()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "brand-manifest"); await SetAdminBrand(host, a, "Manifest A", null);
        using var client = host.Client(a.Host); var manifest = await AdminManifest(client, "Manifest A");
        Assert.Equal("/Admin/Dashboard", manifest["start_url"]!.GetValue<string>()); Assert.Equal("/Admin/Dashboard", manifest["id"]!.GetValue<string>());
        Assert.Equal("/Admin", manifest["scope"]!.GetValue<string>()); Assert.Equal("standalone", manifest["display"]!.GetValue<string>());
        var template = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(FindAdminSource(), "wwwroot/admin.webmanifest")))!.AsObject();
        foreach (var key in new[] { "name", "short_name", "description", "screenshots" }) { template.Remove(key); manifest.Remove(key); }
        Assert.True(JsonNode.DeepEquals(template, manifest));
        using var get = await client.GetAsync(AdminManifestUrl);
        using var request = new HttpRequestMessage(HttpMethod.Head, "/ADMIN.WEBMANIFEST?tenant=other"); request.Headers.TryAddWithoutValidation("X-Forwarded-Host", "other.example.test");
        using var head = await client.SendAsync(request); Assert.Equal(HttpStatusCode.OK, head.StatusCode); AdminNoStore(head);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync()); Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
        using var post = await client.PostAsync(AdminManifestUrl, new StringContent("ignored")); Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode); AdminNoStore(post);
        Assert.Equal(new[] { "GET", "HEAD" }, post.Content.Headers.Allow);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AdminBrandingHttpPlatformUnknownCookieMembershipAndLicenseBoundariesRemain()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true); var a = await HotelAsync(host, "brand-access"); var b = await HotelAsync(host, "brand-other");
        await SetAdminBrand(host, a, "Access A", null); await SetAdminBrand(host, b, "Access B", null);
        using var unknown = host.Client("unknown.localhost"); Assert.Equal(HttpStatusCode.NotFound, (await unknown.GetAsync(AdminManifestUrl)).StatusCode);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost); Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(AdminManifestUrl)).StatusCode);
        var cookies = new CookieContainer(); using var owner = host.Client(a.Host, cookies); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var other = host.Client(b.Host); using (var forged = new HttpRequestMessage(HttpMethod.Get, AdminManifestUrl))
        {
            forged.Headers.Add("Cookie", cookies.GetCookieHeader(owner.BaseAddress!)); using var response = await other.SendAsync(forged);
            // Invalid host-bound credentials may become an anonymous request. Public metadata must still belong to B.
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            Assert.Equal("Access B Admin", json["name"]!.GetValue<string>()); Assert.DoesNotContain("Access A", json.ToJsonString());
            Assert.True(response.Headers.CacheControl!.NoStore);
        }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff); AdminPageBrand(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"), "Access A"); await AdminManifest(owner, "Access A");
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var actor = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic expired"), actor.Id);
        }
        AdminPageBrand(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"), "Access A"); await AdminManifest(owner, "Access A");
        await MembershipAsync(host, a, TenantRole.Administrator, false);
        using (var denied = await owner.GetAsync("/Admin/Calendar")) Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
        // Revoked credentials cannot open the panel; the same host's public metadata remains available.
        await AdminManifest(owner, "Access A");
        using var anonymous = host.Client(a.Host); await AdminManifest(anonymous, "Access A");
    }

    private static string FindAdminSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        { var path = Path.Combine(dir.FullName, "IVA.HotelManagement.Web"); if (File.Exists(Path.Combine(path, "IVA.HotelManagement.Web.csproj"))) return path; }
        throw new InvalidOperationException("Frozen application source not found");
    }
}
