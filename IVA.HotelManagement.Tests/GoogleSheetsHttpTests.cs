using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.GoogleSheets;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class GoogleSheetsHttpTests
{
    private const string Screen = "/Admin/GoogleSheetsSettings";
    private sealed record Hotel(Guid Id, string Host, string Email, string OwnerId);
    private sealed class Probe
    {
        public ConcurrentBag<(Guid Id, string? Sheet, string? Email)> Calls { get; } = [];
        public Guid? FailTenant;
        public string SecretError = "synthetic private remote error";
    }
    private sealed class Sheets(IServiceProvider sp, Probe probe) : IGoogleSheetsClient
    {
        private readonly GoogleSheetsTests.FakeSheets inner = new(DateTime.Today);
        private async Task Touch(string room)
        {
            var id = sp.GetRequiredService<ITenantContext>().Tenant.Id;
            var sheet = await sp.GetRequiredService<ISiteSettingService>().GetValueAsync(GoogleSheetsSettingKeys.SpreadsheetId);
            var account = await sp.GetRequiredService<TenantGoogleSheetsCredentialStore>().ReadAsync();
            probe.Calls.Add((id, sheet, account?.Email));
            if (id == probe.FailTenant && room == "101") throw new InvalidOperationException(probe.SecretError);
        }
        public async Task<Dictionary<DateTime,int>> GetDateRowMapAsync(string tabName)
        { await Touch(tabName); return await inner.GetDateRowMapAsync(tabName); }
        public Task<Dictionary<int,string>> GetColumnValuesAsync(string tabName,string columnLetter)=>inner.GetColumnValuesAsync(tabName,columnLetter);
        public Task WriteRoomDaysAsync(string tabName,Dictionary<int,RoomDayRow> rows)=>inner.WriteRoomDaysAsync(tabName,rows);
        public Task WriteExpenseRowsAsync(string tabName,int start,IReadOnlyList<ExpenseRow> rows)=>inner.WriteExpenseRowsAsync(tabName,start,rows);
    }
    private static Task<IsolatedSaasHost> Host(Probe probe, SecretLogProbe? logs = null) => IsolatedSaasHost.StartAsync(configureServices:s=>
    {
        s.RemoveAll<IGoogleSheetsClient>();
        s.AddScoped<IGoogleSheetsClient>(sp=>new Sheets(sp,probe));
        if(logs!=null)s.AddSingleton<ILoggerProvider>(logs);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Imported_enabled_hotel_without_json_is_blocked_and_panel_explains_with_zero_google_requests()
    {
        var probe=new Probe();await using var host=await Host(probe);
        var a=await Seed(host,"sheets-no-json");using var client=host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(client,a.Email);
        var raw=await IsolatedSaasHost.PageAsync(client,Screen);
        await Capture("blocked",raw);
        var page=WebUtility.HtmlDecode(raw);
        Assert.Contains("JSON'u kayıtlı değil",page);
        Assert.Contains("data-sheets-disabled",page);
        Assert.Contains("keep-place.js",page);
        using var run=await IsolatedSaasHost.PostAsync(client,Screen,Screen+"/SyncNow",new());
        Assert.Equal(HttpStatusCode.Redirect,run.StatusCode);
        Assert.EndsWith("#sheetsStatus",run.Headers.Location!.OriginalString);
        var worker=new GoogleSheetsSyncWorker(host.Services.GetRequiredService<TenantJobDispatcher>(),NullLogger<GoogleSheetsSyncWorker>.Instance);
        await worker.RunOnceAsync();Assert.Empty(probe.Calls);
        Assert.DoesNotContain("google_sheets_credentials_path",page);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Json_upload_paste_replace_delete_and_error_paths_never_echo_secrets_in_http_logs_or_status()
    {
        var logs=new SecretLogProbe();var probe=new Probe();await using var host=await Host(probe,logs);
        var a=await Seed(host,"sheets-secret");using var client=host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(client,a.Email);
        var json=GoogleSheetsTests.AccountJson();
        using(var save=await IsolatedSaasHost.PostAsync(client,Screen,Screen+"/SaveCredentials",new(){["credentialJson"]=json}))
            Assert.Equal(HttpStatusCode.Redirect,save.StatusCode);
        var page=await IsolatedSaasHost.PageAsync(client,Screen);
        Assert.Contains("synthetic@sheet-test.iam.gserviceaccount.com",page);
        AssertNoSecrets(page,json);
        var invalid=json.Replace("service_account","authorized_user");
        using(var save=await IsolatedSaasHost.PostAsync(client,Screen,Screen+"/SaveCredentials",new(){["credentialJson"]=invalid}))
            Assert.Equal(HttpStatusCode.Redirect,save.StatusCode);
        page=await IsolatedSaasHost.PageAsync(client,Screen);AssertNoSecrets(page,json);
        var replacement=GoogleSheetsTests.AccountJson("replacement@sheet-test.iam.gserviceaccount.com");
        using(var form=new MultipartFormDataContent())
        {
            form.Add(new StringContent(IsolatedSaasHost.Input(page,"__RequestVerificationToken")),"__RequestVerificationToken");
            form.Add(new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(replacement)),"file","synthetic.json");
            using var save=await client.PostAsync(Screen+"/SaveCredentials",form);
            Assert.Equal(HttpStatusCode.Redirect,save.StatusCode);
        }
        page=await IsolatedSaasHost.PageAsync(client,Screen);Assert.Contains("replacement@",page);AssertNoSecrets(page,replacement);
        await Capture("configured",page);
        probe.FailTenant=a.Id;probe.SecretError=replacement;
        using(var run=await IsolatedSaasHost.PostAsync(client,Screen,Screen+"/SyncNow",new()))
            Assert.Equal(HttpStatusCode.Redirect,run.StatusCode);
        page=await IsolatedSaasHost.PageAsync(client,Screen);
        Assert.Contains("data-sync-outcome=\"Partial\"",page);AssertNoSecrets(page,replacement);
        await using(var scope=host.Services.CreateAsyncScope())
        {
            var sp=scope.ServiceProvider;await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db=sp.GetRequiredService<ApplicationDbContext>();
            AssertNoSecrets((await db.SiteSettings.SingleAsync(s=>s.Key==GoogleSheetsSettingKeys.LastRun)).Value!,replacement);
            Assert.DoesNotContain("PRIVATE KEY",(await db.TenantIntegrationCredentials.SingleAsync(c=>c.Section==TenantGoogleSheetsCredentialStore.Section)).ProtectedPayload);
        }
        Assert.All(logs.Lines,line=>AssertNoSecrets(line,replacement));
        using(var delete=await IsolatedSaasHost.PostAsync(client,Screen,Screen+"/DeleteCredentials",new()))
            Assert.Equal(HttpStatusCode.Redirect,delete.StatusCode);
        page=await IsolatedSaasHost.PageAsync(client,Screen);Assert.DoesNotContain("replacement@",page);
        Assert.Contains("data-sheets-disabled",page);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Dispatcher_isolates_credentials_skips_missing_inactive_expired_and_recovers_next_cycle()
    {
        var probe=new Probe();await using var host=await Host(probe);
        var a=await Seed(host,"sheets-a");var b=await Seed(host,"sheets-b");
        var c=await Seed(host,"sheets-expired");var d=await Seed(host,"sheets-inactive");
        foreach(var hotel in new[]{a,c,d})await Credentials(host,hotel,GoogleSheetsTests.AccountJson(hotel.Host+"@sheet-test.iam.gserviceaccount.com"));
        await using(var scope=host.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t=>t.Id==d.Id)).IsActive=false;
            db.TenantSubscriptions.Add(new(){HotelId=c.Id,PeriodStart=DateOnly.FromDateTime(DateTime.Today.AddYears(-2)),PeriodEnd=DateOnly.FromDateTime(DateTime.Today.AddYears(-1)),State=SubscriptionState.Active,Revision=1,UpdatedAtUtc=DateTime.UtcNow});
            await db.SaveChangesAsync();
        }
        var clock=new Clock();var worker=new GoogleSheetsSyncWorker(host.Services.GetRequiredService<TenantJobDispatcher>(),NullLogger<GoogleSheetsSyncWorker>.Instance,clock);
        probe.FailTenant=a.Id;await worker.RunOnceAsync();
        Assert.Equal(2,probe.Calls.Count);Assert.All(probe.Calls,call=>
        {
            Assert.Equal(a.Id,call.Id);Assert.Equal("sheet-sheets-a",call.Sheet);
            Assert.Equal(a.Host+"@sheet-test.iam.gserviceaccount.com",call.Email);
        });
        // A'daki oda hatası ikinci odayı engellemez; sonraki döngü de işler.
        probe.FailTenant=null;clock.Now=clock.Now.AddMinutes(16);await worker.RunOnceAsync();Assert.Equal(4,probe.Calls.Count);
        await Credentials(host,b,GoogleSheetsTests.AccountJson("b@sheet-test.iam.gserviceaccount.com"));
        clock.Now=clock.Now.AddMinutes(16);await worker.RunOnceAsync();
        Assert.Contains(probe.Calls,call=>call.Id==b.Id&&call.Sheet=="sheet-sheets-b"&&call.Email=="b@sheet-test.iam.gserviceaccount.com");
        Assert.DoesNotContain(probe.Calls,call=>call.Id==c.Id||call.Id==d.Id);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task Only_owner_and_administrator_can_see_menu_or_write_and_csrf_is_enforced()
    {
        var probe=new Probe();await using var host=await Host(probe);var a=await Seed(host,"sheets-roles");
        using var client=host.Client(a.Host);await IsolatedSaasHost.LoginAsync(client,a.Email);
        var page=await IsolatedSaasHost.PageAsync(client,Screen);
        Assert.Contains("href=\"/Admin/GoogleSheetsSettings\"",page);
        using(var noCsrf=await client.PostAsync(Screen+"/DeleteCredentials",new FormUrlEncodedContent(new Dictionary<string,string>())))
            Assert.Equal(HttpStatusCode.BadRequest,noCsrf.StatusCode);
        foreach(var role in new[]{TenantRole.Staff,TenantRole.Administrator})
        {
            await using(var scope=host.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                (await db.TenantMemberships.SingleAsync(m=>m.TenantId==a.Id&&m.UserId==a.OwnerId)).Role=role;
                await db.SaveChangesAsync();
            }
            using(var expire=await client.GetAsync("/Admin/Dashboard")){}
            await IsolatedSaasHost.LoginAsync(client,a.Email);
            using var response=await client.GetAsync(Screen);
            if(role==TenantRole.Administrator)Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            else
            {
                Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);
                Assert.Contains("AccessDenied",response.Headers.Location!.OriginalString);
                using var denied=await client.PostAsync(Screen+"/SyncNow",new FormUrlEncodedContent(new Dictionary<string,string>()));
                Assert.Equal(HttpStatusCode.Redirect,denied.StatusCode);
            }
        }
    }

    private static void AssertNoSecrets(string value,string json)
    {
        Assert.DoesNotContain(json,value);
        Assert.DoesNotContain("BEGIN PRIVATE KEY",value);
        Assert.DoesNotContain("synthetic-not-a-real-key",value);
    }
    private static async Task Capture(string name,string html)
    {
        var configured=Environment.GetEnvironmentVariable("IVA_H5_CAPTURE_ROOT");
        if(string.IsNullOrEmpty(configured))return;
        var expected=Path.Combine(IsolatedSaasHost.FindRepository(),"tmp","h5","visual");
        if(Path.GetFullPath(configured)!=expected||name is not ("blocked" or "configured"))throw new InvalidOperationException();
        Directory.CreateDirectory(expected);
        await File.WriteAllTextAsync(Path.Combine(expected,name+".html"),html);
    }
    private static async Task Credentials(IsolatedSaasHost host,Hotel hotel,string json)
    {
        await using var scope=host.Services.CreateAsyncScope();var sp=scope.ServiceProvider;
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        await sp.GetRequiredService<TenantGoogleSheetsCredentialStore>().SaveAsync(json);
    }
    private static async Task<Hotel> Seed(IsolatedSaasHost host,string slug)
    {
        await using var scope=host.Services.CreateAsyncScope();var sp=scope.ServiceProvider;
        var email=slug+"@example.test";
        var result=await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug,"Synthetic "+slug,email,IsolatedSaasHost.Password,"Synthetic Owner");
        var catalog=sp.GetRequiredService<TenantCatalogService>();var domain=await catalog.AddDomainAsync(result.Tenant.Id,slug+".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id,domain.Id);await catalog.SetActiveAsync(result.Tenant.Id,true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        var settings=sp.GetRequiredService<ISiteSettingService>();await settings.SetValueAsync("setup_completed","true");
        await settings.SetValueAsync(GoogleSheetsSettingKeys.SyncEnabled,"true");
        await settings.SetValueAsync(GoogleSheetsSettingKeys.SpreadsheetId,"sheet-"+slug);
        await settings.SetValueAsync(GoogleSheetsSettingKeys.CredentialsPath,"synthetic-unused-path");
        var db=sp.GetRequiredService<ApplicationDbContext>();
        db.Rooms.AddRange(new Room{RoomCode="101",Name="Synthetic 101",BasePrice=100,IsActive=true},
            new Room{RoomCode="102",Name="Synthetic 102",BasePrice=100,IsActive=true});await db.SaveChangesAsync();
        var owner=await db.TenantMemberships.SingleAsync(m=>m.TenantId==result.Tenant.Id&&m.Role==TenantRole.Owner);
        return new(result.Tenant.Id,domain.Host,email,owner.UserId);
    }
    private sealed class Clock:TimeProvider
    {
        public DateTimeOffset Now=DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
}
