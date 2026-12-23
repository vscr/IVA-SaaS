using System.Net;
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
    private static string PanelOpenUrl(string target)=>"/panel-open?u="+Uri.EscapeDataString(target);
    private static string PanelDestination(string html)=>WebUtility.HtmlDecode(Assert.Single(Regex.Matches(html,"id=\"panelDestination\" href=\"([^\"]*)\"" )).Groups[1].Value);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpBridgePreservesEncodedDestinationAndCannotInjectScriptOrCacheHtml()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-safe");using var owner=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(owner,a.Email);
        var before=await RefundHttpDigest(host);var target="/Admin/Calendar?name=</script><script>alert(1)</script>&quote=\"'&day=2026-10-27#selection";
        using(var response=await owner.GetAsync(PanelOpenUrl(target))){Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.Equal("text/html",response.Content.Headers.ContentType!.MediaType);
            var html=await response.Content.ReadAsStringAsync();Assert.Equal(target,PanelDestination(html));Assert.DoesNotContain("<script>alert",html);Assert.DoesNotContain("location.replace(",html);
            Assert.Contains("/js/admin-pwa.js?v=",html);Assert.Contains("defer",html);Assert.Contains("Panele devam et",html);Assert.DoesNotContain("adminSidebar",html);
            Assert.True(response.Headers.CacheControl!.NoStore);Assert.Equal("no-store",response.Headers.GetValues("CDN-Cache-Control").Single());Assert.Equal("no-store",response.Headers.GetValues("Cloudflare-CDN-Cache-Control").Single());
            Assert.Contains("script-src 'self'",response.Headers.GetValues("Content-Security-Policy").Single());Assert.Equal("DENY",response.Headers.GetValues("X-Frame-Options").Single());Assert.Equal("no-referrer",response.Headers.GetValues("Referrer-Policy").Single());
        }
        Assert.Equal(before,await RefundHttpDigest(host));
        Assert.Contains("/js/admin-pwa.js?v=",await IsolatedSaasHost.PageAsync(owner,"/Admin/Calendar"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpUnsafeDestinationsUseAdminRootAndPostCannotExecuteTargetAction()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-invalid");using var owner=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(owner,a.Email);var before=await RefundHttpDigest(host);
        foreach(var target in new[]{"https://foreign.test/Admin","//foreign.test/Admin","/Admin/../Account/Logout","/Admin/%2e%2e/Account/Logout","/Admin/%252e%252e/Account","/Admin/%2f%2fforeign.test","/Admin\\..\\Account","/Platform","/Admin?x="+new string('x',4100)})
            using(var response=await owner.GetAsync(PanelOpenUrl(target))){Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.Null(response.Headers.Location);Assert.Equal("/Admin",PanelDestination(await response.Content.ReadAsStringAsync()));}
        using(var response=await owner.PostAsync(PanelOpenUrl("/Admin/ReservationManagement/Delete/1"),new FormUrlEncodedContent(new Dictionary<string,string>())))Assert.Equal(HttpStatusCode.MethodNotAllowed,response.StatusCode);
        Assert.Equal(before,await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpStaffNavigationStillEnforcesTargetRecordAndFinancePermissions()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-staff-a");var b=await HotelAsync(host,"pwa-staff-b");
        int own,foreign;foreach(var hotel in new[]{a,b}){
            await using var scope=host.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row=new Reservation{RoomId=hotel.Room,GuestName="PWA synthetic",CheckInDate=Day,CheckOutDate=Day.AddDays(2),TotalPrice=100,Status=ReservationStatus.Confirmed};db.Reservations.Add(row);await db.SaveChangesAsync();
        }
        await using(var scope=host.Services.CreateAsyncScope()){var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();own=await db.Reservations.IgnoreQueryFilters().Where(r=>r.TenantId==a.Id).Select(r=>r.Id).SingleAsync();foreign=await db.Reservations.IgnoreQueryFilters().Where(r=>r.TenantId==b.Id).Select(r=>r.Id).SingleAsync();}
        using var staff=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(staff,a.Email);await MembershipAndLoginAsync(host, a, staff, TenantRole.Staff);var before=await RefundHttpDigest(host);
        foreach(var target in new[]{"/Admin/Calendar",RefundDetail(own),RefundDetail(foreign),"/Admin/Cash"}){
            using(var bridge=await staff.GetAsync(PanelOpenUrl(target))){Assert.Equal(HttpStatusCode.OK,bridge.StatusCode);Assert.Equal(target,PanelDestination(await bridge.Content.ReadAsStringAsync()));}
            using(var response=await staff.GetAsync(target)){
                if(target=="/Admin/Cash"){Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);Assert.Contains("AccessDenied",response.Headers.Location!.OriginalString);}
                else if(target==RefundDetail(foreign))Assert.Equal(HttpStatusCode.NotFound,response.StatusCode);else Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            }
        }
        Assert.Equal(before,await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpTenantCookiePlatformUnknownAndRevokedMembershipBoundariesHold()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-host-a");var b=await HotelAsync(host,"pwa-host-b");
        using var anonymous=host.Client(a.Host);AssertLoginChallenge(await anonymous.GetAsync(PanelOpenUrl("/Admin/Calendar")));
        var cookies=new CookieContainer();using var owner=host.Client(a.Host,cookies);await IsolatedSaasHost.LoginAsync(owner,a.Email);var cookie=cookies.GetCookieHeader(owner.BaseAddress!);
        using var other=host.Client(b.Host);using(var request=new HttpRequestMessage(HttpMethod.Get,PanelOpenUrl("/Admin/Calendar"))){request.Headers.Add("Cookie",cookie);using var response=await other.SendAsync(request);Assert.NotEqual(HttpStatusCode.OK,response.StatusCode);}
        using var unknown=host.Client("unknown.localhost");Assert.Equal(HttpStatusCode.NotFound,(await unknown.GetAsync(PanelOpenUrl("/Admin"))).StatusCode);
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);Assert.Equal(HttpStatusCode.NotFound,(await platform.GetAsync(PanelOpenUrl("/Admin"))).StatusCode);
        await MembershipAsync(host,a,TenantRole.Owner,false);using(var denied=await owner.GetAsync(PanelOpenUrl("/Admin")))Assert.NotEqual(HttpStatusCode.OK,denied.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpAdministratorAndReadOnlyLicenseCanNavigateWithoutWrite()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-license");using var owner=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(owner,a.Email);await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        await using(var scope=host.Services.CreateAsyncScope()){var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();var platform=await db.Users.SingleAsync(u=>u.Email==IsolatedSaasHost.PlatformEmail);await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
            new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40),DateOnly.FromDateTime(DateTime.Today).AddDays(-20),1000,SubscriptionState.Active,0,"Expired synthetic"),platform.Id);}
        var before=await RefundHttpDigest(host);using(var bridge=await owner.GetAsync(PanelOpenUrl("/Admin/Calendar")))Assert.Equal(HttpStatusCode.OK,bridge.StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await owner.GetAsync("/Admin/Calendar")).StatusCode);Assert.Equal(before,await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelPwaHttpBridgeRespectsIncompleteSetupInsteadOfOpeningPublicPlaceholder()
    {
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true);var a=await HotelAsync(host,"pwa-setup");using var owner=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(owner,a.Email);
        await using(var scope=host.Services.CreateAsyncScope()){await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed","false");}
        using var response=await owner.GetAsync(PanelOpenUrl("/Admin/Calendar"));Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);Assert.Equal("/Setup",response.Headers.Location!.OriginalString);
    }
}
