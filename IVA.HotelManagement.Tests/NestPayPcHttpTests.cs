extern alias WebHost;
using System.Net;
using System.Xml.Linq;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Xunit;
using PcStore = WebHost::IVA.HotelManagement.Web.Services.TenantIntegrationStore;

namespace IVA.HotelManagement.Tests;
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static NestPayBankCatalog PcCatalog(bool verified = true, bool placeholder = false) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["NestPay:Banks:isbank:Name"]="İş Bankası", ["NestPay:Banks:isbank:Verified"]=verified.ToString(),
            ["NestPay:Banks:isbank:TestGateway"]="https://bank.example.test/3d", ["NestPay:Banks:isbank:TestApi"]="https://bank.example.test/api",
            ["NestPay:Banks:isbank:LiveGateway"]=placeholder ? "TEYIT_EDILECEK" : "https://bank.example.test/live3d",
            ["NestPay:Banks:isbank:LiveApi"]="https://bank.example.test/liveapi"
        }).Build());
    private static Action<IServiceCollection> PcServices(NestPayApiTests.Bank bank, bool verified = true, bool placeholder = false) => services =>
    {
        services.RemoveAll<NestPayBankCatalog>(); services.AddSingleton(PcCatalog(verified,placeholder));
        services.RemoveAll<INestPayStatusQuery>(); services.AddSingleton<INestPayStatusQuery,NestPayApiClient>();
        // IsolatedSaasHost intentionally replaces every factory pipeline handler with a network blocker.
        // Supply a strictly named fake factory; all other recipients remain blocked.
        services.RemoveAll<IHttpClientFactory>(); services.AddSingleton<IHttpClientFactory>(new PcClientFactory(bank));
    };
    private sealed class PcClientFactory(NestPayApiTests.Bank bank) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => name == NestPayApiClient.ClientName
            ? bank.CreateClient(name) : new HttpClient(new BlockedPcHttp());
    }
    private sealed class BlockedPcHttp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            throw new HttpRequestException("External HTTP remains blocked in the NestPay rehearsal.");
    }
    private static async Task PcPayment(IsolatedSaasHost host, RefundHotel row, NestPaySettings settings, bool review = false)
    {
        await NestPaySetup(host, row.Hotel, settings);
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(row.Hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var payment = await db.Payments.SingleAsync(p => p.Id == row.Payment);
        payment.Provider = "NestPay"; payment.ProviderAccountRef = NestPayPaymentService.AccountRefFor(settings);
        if (review)
        {
            payment.Status = "ReviewRequired";
            db.PaymentEntries.RemoveRange(await db.PaymentEntries.Where(e=>e.PaymentId==payment.Id).ToListAsync());
            (await db.Reservations.SingleAsync(r=>r.Id==row.First)).PaidAmount = 100;
            (await db.Reservations.SingleAsync(r=>r.Id==row.Second)).PaidAmount = 0;
        }
        await db.SaveChangesAsync();
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("credit")]
    [InlineData("void")]
    [InlineData("declined")]
    [InlineData("timeout")]
    [InlineData("manual")]
    [InlineData("review")]
    [InlineData("review-manual")]
    public async Task NestPayPcRefundHttpUsesCommonLedgerDecisionAndTenantGuards(string mode)
    {
        using var bank = new NestPayApiTests.Bank();
        bank.Respond = xml => {
            if (mode=="timeout") throw new TaskCanceledException("synthetic timeout");
            var body=NestPayApiTests.Reply(mode=="declined"?"Declined":"Approved",mode=="declined"?"05":"00","new-refund-tx-"+bank.Sent.Count)
                .Replace("order-1",xml.Element("OrderId")!.Value);
            return new(HttpStatusCode.OK){Content=new StringContent(body)};
        };
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true, configureServices:PcServices(bank));
        var a=await RefundHotelAsync(host,"np-pc-"+mode); var b=await RefundHotelAsync(host,"np-pc-foreign");
        bool manual=mode.Contains("manual"), review=mode.StartsWith("review");
        await PcPayment(host,a,NestPayApiTests.Settings(!manual),review);
        using var owner=host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        var html=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));
        if (manual) { Assert.Contains("data-nestpay-manual",html); Assert.Contains(review?"elle iade kaydı aç":"Elle iade kaydı aç",html); }
        foreach(var type in new[]{"Refund","Cancel"})
        {
            var wrong=RefundHttpForm(a,"group","40,00");wrong["PaymentId"]=b.Payment.ToString();wrong["Type"]=type;
            using var denied=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/RefundPayment",wrong);
            Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        }
        Assert.Empty(bank.Sent);
        var form=RefundHttpForm(a,review||mode=="void"?"group":"room",review||mode=="void"?"300,00":"40,00");
        if(review){form["Type"]="ReviewRefund";form.Remove("Scope");}
        if(mode=="void")form["Type"]="Cancel";
        using(var posted=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/RefundPayment",form))
            Assert.Equal(HttpStatusCode.Redirect,posted.StatusCode);
        int refundId;
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var p=await db.Payments.SingleAsync(p=>p.Id==a.Payment);var refund=await db.PaymentRefunds.SingleAsync();refundId=refund.Id;
            var paid=await db.Reservations.Where(r=>r.Id==a.First).Select(r=>r.PaidAmount).SingleAsync();
            Assert.Equal(a.Hotel.Email,refund.CreatedBy); Assert.DoesNotContain("Password",refund.RawResponse??"");
            if(manual||mode=="timeout")
            {
                Assert.Equal("RefundUnknown",p.Status);Assert.Equal("Unknown",refund.Status);Assert.Equal(review?100:200,paid);
                if(manual){Assert.Empty(bank.Sent);Assert.Equal("manual",refund.ProviderReference);}
            }
            else if(mode=="declined"){Assert.Equal("Success",p.Status);Assert.Equal("Failed",refund.Status);Assert.Equal(200,paid);}
            else
            {
                Assert.Equal(review?"ReviewRefunded":"Success",p.Status);
                Assert.Equal(review||mode=="void"?300:40,p.RefundedAmount);
                Assert.Equal(mode=="credit"?160:100,paid);Assert.Equal("Success",refund.Status);
                Assert.StartsWith("new-refund-tx",refund.ProviderReference);
                var sent=Assert.Single(bank.Sent);
                Assert.Equal(mode=="void"?"Void":"Credit",sent.Xml.Element("Type")!.Value);
                Assert.Equal(p.ConversationId,sent.Xml.Element("OrderId")!.Value);
                Assert.Equal(p.ProviderTransactionId,sent.Xml.Element("TransId")!.Value);
            }
        }
        if(manual||mode=="timeout")
        {
            var page=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));
            Assert.Contains(manual?"İade yapıldı":"İade gerçekleşti",page);
            var decision=new Dictionary<string,string>{{"reservationId",a.First.ToString()},{"refundId",refundId.ToString()},{"applied","true"}};
            using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ResolveRefund",decision)){}
            using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ResolveRefund",decision)){}
        }
        else if(mode=="credit")
        {
            using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/RefundPayment",RefundHttpForm(a,"group","260,00"))){}
        }
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach(var row in await db.Reservations.ToListAsync())
                Assert.Equal(row.PaidAmount,await db.PaymentEntries.Where(e=>e.ReservationId==row.Id).SumAsync(e=>e.Amount));
            var p=await db.Payments.SingleAsync(p=>p.Id==a.Payment);
            Assert.Equal(review? "ReviewRefunded":"Success",p.Status);
            Assert.Equal(mode=="declined"?0:review||mode is "credit" or "void"?300:40,p.RefundedAmount);
            Assert.Equal(mode=="credit"?2:manual?0:1,bank.Sent.Count);
        }
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Hotel.Id);
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().PaymentRefunds.ToListAsync());
        }
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("approved")]
    [InlineData("live")]
    [InlineData("declined")]
    [InlineData("timeout")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("transaction")]
    public async Task NestPayPcCallbackUsesActualOrderStatusAndReviewCanReconcile(string mode)
    {
        using var bank=new NestPayApiTests.Bank();
        bank.Respond=xml=>{
            if(mode=="timeout")throw new TaskCanceledException();
            var status=XElement.Parse(NestPayApiTests.Status(xml.Element("OrderId")!.Value,mode=="amount"?95.94m:95.93m,mode=="transaction"?"wrong-tx":"tx-1"));
            if(mode=="declined")status.Element("Response")!.Value="Declined";
            if(mode=="currency")status.Element("Currency")!.Value="978";
            return new(HttpStatusCode.OK){Content=new StringContent(status.ToString())};
        };
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:PcServices(bank));
        var hotel=await HotelAsync(host,"np-query-"+mode);
        await using(var scope=host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id,"Synthetic",[ModuleKeys.OnlinePayment]);
        var settings=NestPayApiTests.Settings();if(mode=="live")settings.Environment="live";
        await NestPaySetup(host,hotel,settings);
        var booking=await NestPayBooking(host,hotel);
        PaymentInitResultDto start;
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            start=await scope.ServiceProvider.GetRequiredService<IPaymentManagementService>().StartPaymentAsync(booking.Id,$"http://{hotel.Host}:{host.Port}","127.0.0.1","tr");
        }
        Assert.True(start.Success);var cid=start.RedirectFields!["oid"]!;
        using var guest=host.Client(hotel.Host);
        var fields=NestPayTests.Callback(cid);
        using(var posted=await guest.PostAsync(new Uri(start.RedirectFields["okUrl"]!).PathAndQuery,new FormUrlEncodedContent(fields.Select(f=>new KeyValuePair<string,string>(f.Key,f.Value??"")))))
            Assert.Equal(HttpStatusCode.Redirect,posted.StatusCode);
        var snapshot=await NestPaySnapshot(host,hotel,cid);
        var approved=mode is "approved" or "live";
        Assert.Equal(approved?"Success":"ReviewRequired",snapshot.Payment.Status);
        Assert.Equal(approved?95.93m:0,snapshot.Paid);Assert.Single(bank.Sent);
        if(!approved)
        {
            bank.Respond=xml=>new(HttpStatusCode.OK){Content=new StringContent(NestPayApiTests.Status(xml.Element("OrderId")!.Value))};
            using var owner=host.Client(hotel.Host);await IsolatedSaasHost.LoginAsync(owner,hotel.Email);
            var form=new Dictionary<string,string>{{"paymentId",snapshot.Payment.Id.ToString()},{"reservationId",booking.Id.ToString()}};
            using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(booking.Id),"/Admin/ReservationManagement/ReconcilePayment",form)){}
            using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(booking.Id),"/Admin/ReservationManagement/ReconcilePayment",form)){}
            var final=await NestPaySnapshot(host,hotel,cid);
            Assert.Equal("Success",final.Payment.Status);Assert.Equal(95.93m,final.Paid);Assert.Equal(1,final.Entries);Assert.Equal(2,bank.Sent.Count);
        }
    }
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("nest-b", true)]
    [InlineData("iyzico", true)]
    [InlineData("nest-b", false)]
    public async Task NestPayPcArchivedRefundUsesOriginalApiWhileProviderChanges(string selection, bool api)
    {
        using var bank=new NestPayApiTests.Bank();
        bank.Respond=xml=>new(HttpStatusCode.OK){Content=new StringContent(NestPayApiTests.Reply().Replace("order-1",xml.Element("OrderId")!.Value))};
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:PcServices(bank));
        var row=await RefundHotelAsync(host,"np-archive");
        await using(var scope=host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(row.Hotel.Id,"Synthetic",[ModuleKeys.OnlinePayment]);
        var old=NestPayApiTests.Settings(api); await PcPayment(host,row,old);
        // An existing iyzico account survives a switch to NestPay without contacting iyzico.
        var iyzico=new IyzicoSettings{ApiKey="synthetic-iyzico",SecretKey="synthetic-iyzico-secret",BaseUrl="https://sandbox-api.iyzipay.com"};
        var iyzicoRef=IyzicoPaymentService.AccountRefFor(iyzico);
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(row.Hotel.Id);
            await scope.ServiceProvider.GetRequiredService<PcStore>().SaveAsync("Iyzico",iyzico);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.SiteSettings.SingleAsync(x=>x.Key==PaymentProviders.SettingKey)).Value="iyzico";
            await db.SaveChangesAsync();
            Assert.Equal(iyzicoRef,scope.ServiceProvider.GetRequiredService<IPaymentServiceFactory>().GetActiveProvider().AccountRef);
        }
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);
        var detail="/Platform/"+row.Hotel.Id;
        var form=new Dictionary<string,string>{{"provider","nestpay"},{"bank","isbank"},{"environment","sandbox"},{"enabled","true"},
            {"storeNo","SYNTH002"},{"storeKey","synthetic-new-key"},{"apiUser","synthetic-new-api"},{"apiPassword","synthetic-new-password"}};
        using(await IsolatedSaasHost.PostAsync(platform,detail,detail+"/PaymentProvider",form)){}
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(row.Hotel.Id);
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.True(await db.TenantIntegrationCredentials.AnyAsync(c=>c.Section==PcStore.ArchiveSection("nestpay",NestPayPaymentService.AccountRefFor(old)!)));
            var factory=scope.ServiceProvider.GetRequiredService<IPaymentServiceFactory>();
            Assert.Equal("NestPay",factory.GetActiveProvider().ProviderName);
            Assert.NotEqual(NestPayPaymentService.AccountRefFor(old),factory.GetActiveProvider().AccountRef);
            Assert.Equal(iyzicoRef,factory.GetProviderFor(iyzicoRef).AccountRef);
            if(selection=="iyzico"){(await db.SiteSettings.SingleAsync(x=>x.Key==PaymentProviders.SettingKey)).Value="iyzico";await db.SaveChangesAsync();}
        }
        using var owner=host.Client(row.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,row.Hotel.Email);
        using(await IsolatedSaasHost.PostAsync(owner,RefundDetail(row.First),"/Admin/ReservationManagement/RefundPayment",RefundHttpForm(row,"room","40,00"))){}
        if(api)
        {
            var sent=Assert.Single(bank.Sent);Assert.Equal(old.StoreNo,sent.Xml.Element("ClientId")!.Value);
            Assert.Equal(old.ApiUser,sent.Xml.Element("Name")!.Value);Assert.Equal(old.ApiPassword,sent.Xml.Element("Password")!.Value);
        }
        else {Assert.Empty(bank.Sent);Assert.Contains("İade yapıldı",WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,RefundDetail(row.First))));}
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true,true,false,true,true)]
    [InlineData(false,true,false,true,false)]
    [InlineData(true,false,false,true,false)]
    [InlineData(true,true,true,true,false)]
    [InlineData(false,false,false,false,true)]
    public async Task NestPayPcPlatformLiveFormRejectsEveryMissingRequirement(bool verified,bool api,bool placeholder,bool live,bool expected)
    {
        using var bank=new NestPayApiTests.Bank();
        await using var host=await IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:PcServices(bank,verified,placeholder));
        var hotel=await HotelAsync(host,"np-live-gate");
        await using(var scope=host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id,"Synthetic",[ModuleKeys.OnlinePayment]);
        using var platform=host.Client(IsolatedSaasHost.PlatformHost);await IsolatedSaasHost.LoginAsync(platform,IsolatedSaasHost.PlatformEmail);
        var detail="/Platform/"+hotel.Id;
        var form=new Dictionary<string,string>{{"provider","nestpay"},{"bank","isbank"},{"environment",live?"live":"sandbox"},{"enabled","true"},{"confirmLive","true"},
            {"storeNo","SYNTH001"},{"storeKey","synthetic-store-key"},{"apiUser",api?"synthetic-api":""},{"apiPassword",api?"synthetic-password":""}};
        using(await IsolatedSaasHost.PostAsync(platform,detail,detail+"/PaymentProvider",form)){}
        await using(var scope=host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var stored=scope.ServiceProvider.GetRequiredService<PcStore>().Read<NestPaySettings>("NestPay");
            Assert.Equal(expected,stored!=null);
            if(expected){Assert.Equal(live?"live":"sandbox",stored!.Environment);Assert.True(scope.ServiceProvider.GetRequiredService<IPaymentServiceFactory>().GetActiveProvider().IsConfigured);}
        }
        Assert.Empty(bank.Sent);
        var html=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform,detail));
        Assert.DoesNotContain("value=\"synthetic-store-key\"",html);Assert.DoesNotContain("value=\"synthetic-password\"",html);
        if(!expected)Assert.Contains("Canlı",html);
    }

}
