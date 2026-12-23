extern alias WebHost;
using System.Net;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;
using SupportStore = WebHost::IVA.HotelManagement.Web.Services.TenantIntegrationStore;
using SupportAudit = WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelSupportAudit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private sealed record ChannelFixture(Hotel Hotel, int Type, int Member, int Revision, int Job, int Issue, string Property);
    private class SupportRemote : HttpMessageHandler
    {
        public int Calls;
        // 22.11.2026: sahip ekranının tek Channex çağrısı önbellekli, yalnız okuma "GET channels" (bağlı siteler);
        // bunun dışındaki her istek burada sayılır ve sıfır kalmalıdır.
        public int OtherCalls;
        public List<string> Errors = [];
        protected virtual HttpResponseMessage Respond(HttpRequestMessage request) =>
            new(HttpStatusCode.OK) { Content = new StringContent("{\"data\":[]}") };
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (!IsChannelList(request)) Interlocked.Increment(ref OtherCalls);
            return await RespondAsync(request, ct);
        }
        protected virtual Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(Respond(request));
        public static bool IsChannelList(HttpRequestMessage request) => request.Method == HttpMethod.Get
            && request.RequestUri!.AbsolutePath.EndsWith("/api/v1/channels", StringComparison.Ordinal);
    }
    private sealed class SupportLogs(SupportRemote remote) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string category)=>this;
        public IDisposable? BeginScope<TState>(TState state) where TState:notnull=>null;
        public bool IsEnabled(LogLevel level)=>level>=LogLevel.Error;
        public void Log<TState>(LogLevel level,EventId id,TState state,Exception? ex,Func<TState,Exception?,string> format)
        { if(level>=LogLevel.Error)remote.Errors.Add(ex?.ToString()??format(state,ex)); }
        public void Dispose(){}
    }
    private static async Task<string> ChannelPage(HttpClient client,string path,SupportRemote remote)
    {
        using var response=await client.GetAsync(path);
        Assert.True(response.StatusCode==HttpStatusCode.OK,string.Join(Environment.NewLine,remote.Errors));
        return await response.Content.ReadAsStringAsync();
    }
    private sealed class SupportEmail : IEmailService
    {
        public List<(string To, string Body)> Sent = [];
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
        public Task<(bool Success,string? Error)> SendEmailAsync(string to,string name,string subject,string body)
        { Sent.Add((to,body)); return Task.FromResult<(bool,string?)>((true,null)); }
    }
    private static Action<IServiceCollection> ChannelServices(SupportRemote remote, SupportEmail? email = null) => services =>
    {
        services.AddLogging(b=>b.AddProvider(new SupportLogs(remote)));
        services.RemoveAll<ChannexStagingClient>();
        services.AddScoped(_ => new ChannexStagingClient(new HttpClient(remote, false)));
        if (email != null) { services.RemoveAll<IEmailService>(); services.AddSingleton<IEmailService>(email); }
    };
    private static async Task<ChannelFixture> ChannelHotel(IsolatedSaasHost host,string slug,bool stale=false)
    {
        var hotel = await HotelAsync(host,slug);
        var property = Guid.NewGuid().ToString("D");
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id,"Synthetic",[ModuleKeys.ChannelChannex]);
        await scope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Services.ChannexActivationService>().GrantAsync(hotel.Id);
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t=>t.Id==hotel.Id);
        tenant.ChannexWebhookEnabled=true;tenant.ChannexWebhookPropertyId=property;
        await scope.ServiceProvider.GetRequiredService<SupportStore>().SaveAsync("Channex",new ChannexOptions {
            Enabled=true,ApiKey="synthetic-channel-key",PropertyId=property,WebhookSecret=new string('x',40) });
        var connection = new ChannelConnection {ProviderCode=ChannexStagingMappingService.ProviderCode,
            DisplayName="Synthetic channel",ApiBaseUrl=ChannexStagingClient.StagingBaseUrl,IsEnabled=true,LastSuccessfulSyncAt=DateTime.UtcNow };
        var mapping = new ChannelPropertyMapping {ChannelConnection=connection,ExternalPropertyId=property,PropertyName="Synthetic hotel"};
        var type = new ChannelRoomType { ChannelPropertyMapping=mapping,Code="synthetic",Title="Synthetic type" };
        var member = new ChannelRoomTypeMember {ChannelRoomType=type,RoomId=hotel.Room,IsActive=true};
        db.ChannelRoomTypeMembers.Add(member);
        var reservation = new Reservation {RoomId=hotel.Room,GuestName="Synthetic Guest",CheckInDate=Day,CheckOutDate=Day.AddDays(2),Source="Booking.com"};
        var revision = new ChannelBookingRevision {ChannelConnection=connection,Reservation=reservation,ExternalRevisionId=Guid.NewGuid().ToString(),
            ExternalBookingId=Guid.NewGuid().ToString(),UniqueBookingId=Guid.NewGuid().ToString(),OtaReservationCode="OTA-SYNTHETIC",
            ChannelCode="channex",OtaChannel="Booking.com",Status=ChannelBookingRevisionStatus.Modified,ReceivedAt=DateTime.UtcNow,RequiresReview=true};
        var job = new ChannelSyncOutbox {ChannelConnection=connection,IdempotencyKey=Guid.NewGuid().ToString(),Status=ChannelSyncStatus.Failed,LastError="raw technical error"};
        var issue = new ChannelSyncIssue {ChannelConnection=connection,IssueType="booking_modification",ExternalReference=revision.ExternalBookingId,Message="raw technical error"};
        db.ChannelBookingRevisions.Add(revision);db.ChannelSyncOutbox.Add(job);db.ChannelSyncIssues.Add(issue);
        db.ChannexSyncStates.Add(new ChannexSyncState {ChannelConnection=connection,LastReadbackStatus="full",LastReadbackAt=DateTime.UtcNow,
            LastFeedPollAt=DateTime.UtcNow.AddMinutes(stale?-30:-1)});
        await db.SaveChangesAsync();
        return new(hotel,type.Id,member.Id,revision.Id,job.Id,issue.Id,property);
    }
    private static readonly string[] MovedChannelPosts = ["ContentSync","MigrateLegacyRatePlan","SetMealType","QueueFull","Run","Doctor","Recover","Retry",
        "RoomTypes/Initialize","RoomTypes/Create","RoomTypes/Rename","RoomTypes/AddMember","RoomTypes/RemoveMember","RoomTypes/Delete","RoomTypes/Repair",
        "RoomTypes/BindPending","RoomTypes/SaveRestriction","RoomTypes/DeleteRestriction"];

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelSimpleOwnerHasFiveSectionsAndEveryMovedPostIsClosedWithoutMutation()
    {
        using var remote=new SupportRemote();await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:ChannelServices(remote));
        var row=await ChannelHotel(host,"channel-simple-owner");
        var jobsBefore=0;
        await using(var seed=host.Services.CreateAsyncScope())
        {
            await seed.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(row.Hotel.Id);
            var data=seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var original=await data.ChannelBookingRevisions.SingleAsync();
            for(var n=0;n<9;n++)
                data.ChannelBookingRevisions.Add(new ChannelBookingRevision {
                    ChannelConnectionId=original.ChannelConnectionId,ExternalRevisionId=Guid.NewGuid().ToString(),
                    ExternalBookingId=Guid.NewGuid().ToString(),UniqueBookingId=Guid.NewGuid().ToString(),
                    OtaChannel="Airbnb",ReceivedAt=DateTime.UtcNow.AddDays(-1),
                    Reservation=new Reservation{RoomId=row.Hotel.Room,GuestName="Earlier Guest "+n,CheckInDate=Day,CheckOutDate=Day.AddDays(1)}
                });
            for(var n=0;n<55;n++)
                data.ChannelBookingRevisions.Add(new ChannelBookingRevision {
                    ChannelConnectionId=original.ChannelConnectionId,ReservationId=original.ReservationId,
                    ExternalRevisionId=Guid.NewGuid().ToString(),ExternalBookingId=original.ExternalBookingId,
                    UniqueBookingId=original.UniqueBookingId,OtaChannel="Booking.com",ReceivedAt=DateTime.UtcNow
                });
            await data.SaveChangesAsync();
            jobsBefore=await data.ChannelSyncOutbox.CountAsync();
        }
        using var owner=host.Client(row.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,row.Hotel.Email);
        const string root="/admin/ChannelManager";
        var html=WebUtility.HtmlDecode(await ChannelPage(owner,root,remote));
        foreach(var text in new[]{"Durum","Bağlı siteler","Son rezervasyonlar","Yapmanız gerekenler","Destek","Booking.com","Synthetic Guest"})Assert.Contains(text,html);
        foreach(var text in new[]{"ContentSync","RoomTypes","ACK","readback","OBP","raw technical error","synthetic-channel-key"})Assert.DoesNotContain(text,html);
        Assert.Equal(10,html.Split("class=\"channel-booking\"").Length-1);
        Assert.Contains("Earlier Guest 8",html);Assert.Contains("Airbnb",html);
        foreach(var action in MovedChannelPosts)
        {
            using var denied=await IsolatedSaasHost.PostAsync(owner,root,root+"/"+action,new(){["id"]=row.Type.ToString(),["typeId"]=row.Type.ToString(),["roomTypeId"]=row.Type.ToString()});
            Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        }
        foreach(var old in new[]{"/RoomTypes","/Revision/"+row.Revision})
        {
            using var result=await owner.GetAsync(root+old);Assert.Equal(HttpStatusCode.Redirect,result.StatusCode);Assert.Equal(root,result.Headers.Location?.OriginalString);
        }
        Assert.Equal(0,remote.OtherCalls);
        await using var scope=host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(row.Hotel.Id);
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal("Synthetic type",(await db.ChannelRoomTypes.SingleAsync()).Title);
        Assert.Equal(jobsBefore,await db.ChannelSyncOutbox.CountAsync());Assert.False((await db.ChannelSyncIssues.SingleAsync()).IsResolved);
        Assert.False(await db.TenantIntegrationCredentials.AnyAsync(c=>c.Section.StartsWith("ChannelAudit:")));
        using(var resolved=await IsolatedSaasHost.PostAsync(owner,root,root+"/ResolveIssue",new(){["id"]=row.Issue.ToString()}))Assert.Equal(HttpStatusCode.Redirect,resolved.StatusCode);
        db.ChangeTracker.Clear();
        Assert.True((await db.ChannelSyncIssues.AsNoTracking().SingleAsync()).IsResolved);
        Assert.Contains("İncelendi olarak işaretlendi.",WebUtility.HtmlDecode(await ChannelPage(owner,root,remote)));
        Assert.Equal(1,remote.Calls); // bağlı kanal listesi: tek GET, ikinci açılış önbellekten
        Assert.Equal(0,remote.OtherCalls);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelSimplePlatformUsesSelectedTenantAuditsWritesAndRejectsForeignIdsBeforeCalls()
    {
        using var remote=new SupportRemote();await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:ChannelServices(remote));
        var a=await ChannelHotel(host,"channel-support-a");var b=await ChannelHotel(host,"channel-support-b",true);
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);
        var root=$"/Platform/{a.Hotel.Id}/Channex";
        var html=WebUtility.HtmlDecode(await ChannelPage(platform,root,remote));
        Assert.Contains("Kanal desteği",html);Assert.Contains(root+"/RoomTypes",html);
        Assert.Contains("Teknik bilgiler",html);Assert.Contains("Son rezervasyon okuması",html);
        Assert.Contains("#channex-setup,#channex-state,#support-operations",html);
        Assert.DoesNotContain("synthetic-channel-key",html);
        var calls=remote.OtherCalls;
        foreach(var path in new[]{"/Revision/"+b.Revision,"/Job/"+b.Job})Assert.Equal(HttpStatusCode.NotFound,(await platform.GetAsync(root+path)).StatusCode);
        foreach(var action in new[]{"Retry","ResolveIssue","RoomTypes/Rename","RoomTypes/Repair","RoomTypes/BindPending","MigrateLegacyRatePlan","SetMealType","RoomTypes/AddMember","RoomTypes/RemoveMember","RoomTypes/Delete","RoomTypes/SaveRestriction","RoomTypes/DeleteRestriction"})
        {
            var foreign=new Dictionary<string,string>{{"id",(action is "Retry"?b.Revision:action is "ResolveIssue"?b.Issue:b.Type).ToString()},
                {"roomTypeId",b.Type.ToString()},{"typeId",b.Type.ToString()},{"memberId",b.Member.ToString()},{"roomId",b.Hotel.Room.ToString()},{"title","Forbidden"}};
            using var denied=await IsolatedSaasHost.PostAsync(platform,root,root+"/"+action,foreign);Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        }
        Assert.Equal(calls,remote.OtherCalls);
        var rooms=WebUtility.HtmlDecode(await ChannelPage(platform,root+"/RoomTypes",remote));
        Assert.Contains(root+"/RoomTypes/Rename",rooms);
        Assert.DoesNotContain("/admin/ChannelManager/RoomTypes/",rooms);
        Assert.Contains("raw technical error",WebUtility.HtmlDecode(await ChannelPage(platform,root+"/Job/"+a.Job,remote)));
        using(var renamed=await IsolatedSaasHost.PostAsync(platform,root,root+"/RoomTypes/Rename",new(){["id"]=a.Type.ToString(),["tenantId"]=b.Hotel.Id.ToString(),["title"]="Selected A"}))
            Assert.Equal(HttpStatusCode.Redirect,renamed.StatusCode);
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(a.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();Assert.Equal("Selected A",(await db.ChannelRoomTypes.SingleAsync()).Title);
            var record=await db.TenantIntegrationCredentials.SingleAsync(c=>c.Section.StartsWith("ChannelAudit:"));
            var audit=scope.ServiceProvider.GetRequiredService<SupportStore>().Read<SupportAudit>(record.Section)!;
            Assert.Equal(a.Hotel.Id,audit.TenantId);Assert.Equal("RenameRoomType",audit.Operation);Assert.NotEmpty(audit.Actor);Assert.NotNull(audit.FinishedAt);
        }
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(b.Hotel.Id);
            Assert.Equal("Synthetic type",(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannelRoomTypes.SingleAsync()).Title);
        }
        using(var tampered=await IsolatedSaasHost.PostAsync(platform,root,root+"/Connection",new(){["id"]=b.Hotel.Id.ToString(),["Environment"]="99"}))
        {
            Assert.Equal(HttpStatusCode.Redirect,tampered.StatusCode);
            Assert.Equal(root,tampered.Headers.Location?.OriginalString);
        }
        using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        Assert.Equal(HttpStatusCode.NotFound,(await owner.GetAsync(root)).StatusCode);
        var list=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform,"/Platform"));Assert.Contains("Kanal sorunu",list);
    }

    // 22.11.2026: aynı engel (Channex kilidi meşgul) sahipte sade cümle, platform desteğinde teknik metin olarak görünür.
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelOwnerSeesPlainBusySentenceWhilePlatformSupportSeesTechnicalText()
    {
        using var remote=new SupportRemote();await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:ChannelServices(remote));
        var row=await ChannelHotel(host,"channel-owner-busy");
        using var owner=host.Client(row.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,row.Hotel.Email);
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);
        const string root="/admin/ChannelManager";var support=$"/Platform/{row.Hotel.Id}/Channex";
        const string technical="Başka bir Channex işlemi çalışıyor";
        await using var scope=host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(row.Hotel.Id);
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using(var gate=new ChannexDatabaseLock(db))
        {
            await gate.AcquireAsync(CancellationToken.None);
            using(var busy=await IsolatedSaasHost.PostAsync(owner,root,root+"/ResolveIssue",new(){["id"]=row.Issue.ToString()}))
                Assert.Equal(HttpStatusCode.Redirect,busy.StatusCode);
            var ownerHtml=WebUtility.HtmlDecode(await ChannelPage(owner,root,remote));
            Assert.Contains(WebHost::IVA.HotelManagement.Web.Infrastructure.ChannelProblemNotice.Busy,ownerHtml);
            foreach(var raw in new[]{technical,"Channex işlemi tamamlanamadı","migration","raw technical error"})Assert.DoesNotContain(raw,ownerHtml);
            using(var busy=await IsolatedSaasHost.PostAsync(platform,support,support+"/ResolveIssue",new(){["id"]=row.Issue.ToString()}))
                Assert.Equal(HttpStatusCode.Redirect,busy.StatusCode);
            Assert.Contains(technical,WebUtility.HtmlDecode(await ChannelPage(platform,support,remote)));
        }
        Assert.False((await db.ChannelSyncIssues.AsNoTracking().SingleAsync()).IsResolved);
        Assert.Equal(0,remote.OtherCalls);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelSimpleSupportIsQueuedTenantLimitedMaskedAndDeliveredToPlatform()
    {
        using var remote=new SupportRemote();var email=new SupportEmail();
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:ChannelServices(remote,email));
        host.Services.GetRequiredService<IConfiguration>()["Platform:SupportEmail"]="support@example.test";
        var a=await ChannelHotel(host,"channel-mail-a");var b=await ChannelHotel(host,"channel-mail-b");
        using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        const string root="/admin/ChannelManager";
        var html=await ChannelPage(owner,root,remote);Assert.Contains("channel-support-note",html);
        using(var noCsrf=await owner.PostAsync(root+"/RequestSupport",new FormUrlEncodedContent(new Dictionary<string,string>())))Assert.Equal(HttpStatusCode.BadRequest,noCsrf.StatusCode);
        using(await IsolatedSaasHost.PostAsync(owner,root,root+"/RequestSupport",new(){["note"]=new string('x',501)})){}
        using(await IsolatedSaasHost.PostAsync(owner,root,root+"/RequestSupport",new(){["note"]="Lütfen kontrol edin <script>unsafe</script>"})){}
        using(await IsolatedSaasHost.PostAsync(owner,root,root+"/RequestSupport",new(){["note"]="second"})){}
        Assert.Contains("10 dakika",WebUtility.HtmlDecode(await ChannelPage(owner,root,remote)));
        Assert.Empty(email.Sent);
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(a.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();var item=await db.NotificationOutbox.SingleAsync(n=>n.Kind==NotificationOutboxKind.ChannelSupport);
            Assert.DoesNotContain("synthetic-channel-key",item.PayloadJson);Assert.DoesNotContain("raw technical error",item.PayloadJson);
            Assert.Equal(1,await scope.ServiceProvider.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(default));
            var sent=Assert.Single(email.Sent);Assert.Equal("support@example.test",sent.To);Assert.Contains(a.Hotel.Host,sent.Body);
            Assert.DoesNotContain("<script>",sent.Body);Assert.DoesNotContain("raw technical error",sent.Body);
            item.CreatedAt=DateTime.UtcNow.AddMinutes(-11);await db.SaveChangesAsync();
        }
        using(await IsolatedSaasHost.PostAsync(owner,root,root+"/RequestSupport",new(){["note"]="After ten minutes"})){}
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(a.Hotel.Id);
            Assert.Equal(2,await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().NotificationOutbox.CountAsync(n=>n.Kind==NotificationOutboxKind.ChannelSupport));
        }
        using var other=host.Client(b.Hotel.Host);await IsolatedSaasHost.LoginAsync(other,b.Hotel.Email);
        using(await IsolatedSaasHost.PostAsync(other,root,root+"/RequestSupport",new(){["note"]="Other hotel"})){}
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(b.Hotel.Id);
            Assert.Single(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().NotificationOutbox.Where(n=>n.Kind==NotificationOutboxKind.ChannelSupport).ToListAsync());
        }
        host.Services.GetRequiredService<IConfiguration>()["Platform:SupportEmail"]=null;
        Assert.DoesNotContain("channel-support-note",await ChannelPage(owner,root,remote));
        Assert.Equal(0,remote.OtherCalls);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelSimpleBadgeUsesEachExistingProblemSourceAndSupportExpiresAfter24Hours()
    {
        using var remote=new SupportRemote();await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:ChannelServices(remote));
        var row=await ChannelHotel(host,"channel-badge-sources");
        await using var platformScope=host.Services.CreateAsyncScope();
        var overview=platformScope.ServiceProvider.GetRequiredService<WebHost::IVA.HotelManagement.Web.Services.ChannelSupportOverview>();
        Assert.Contains(row.Hotel.Id,await overview.ProblemsAsync([row.Hotel.Id],default)); // Failed job.
        await using var scope=host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(row.Hotel.Id);
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var job=await db.ChannelSyncOutbox.SingleAsync();job.Status=ChannelSyncStatus.Completed;
        await db.SaveChangesAsync();
        Assert.Empty(await overview.ProblemsAsync([row.Hotel.Id],default));
        var state=await db.ChannexSyncStates.SingleAsync();state.LastFeedPollAt=DateTime.UtcNow.AddMinutes(-26);await db.SaveChangesAsync();
        Assert.Contains(row.Hotel.Id,await overview.ProblemsAsync([row.Hotel.Id],default));
        state.LastFeedPollAt=DateTime.UtcNow;
        var connection=await db.ChannelConnections.SingleAsync();connection.LastError="synthetic outage";connection.LastSuccessfulSyncAt=DateTime.UtcNow.AddMinutes(-40);
        await db.SaveChangesAsync();
        Assert.Contains(row.Hotel.Id,await overview.ProblemsAsync([row.Hotel.Id],default));
        connection.LastError=null;connection.LastSuccessfulSyncAt=DateTime.UtcNow;
        var request=new NotificationOutbox{Kind=NotificationOutboxKind.ChannelSupport,IdempotencyKey=Guid.NewGuid().ToString(),PayloadJson="{}",CreatedAt=DateTime.UtcNow.AddHours(-23)};
        db.NotificationOutbox.Add(request);await db.SaveChangesAsync();
        Assert.Contains(row.Hotel.Id,await overview.ProblemsAsync([row.Hotel.Id],default));
        request.CreatedAt=DateTime.UtcNow.AddHours(-25);await db.SaveChangesAsync();
        Assert.Empty(await overview.ProblemsAsync([row.Hotel.Id],default));
        Assert.Equal(0,remote.OtherCalls);
    }
}
