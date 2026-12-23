using System.Net;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentReviewHttpGroupQueryCreditsOnceWithRestrictedRoleAndLeavesOtherTenantAlone()
    {
        var reader=new ReviewHttpReader();await using var host=await ReviewHost(reader);var a=await ReviewHotelAsync(host,"review-http-a");var b=await ReviewHotelAsync(host,"review-http-b");
        using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);var before=await RefundHttpDigest(host);
        using(var response=await owner.GetAsync(RefundDetail(a.Second))){Assert.Equal(HttpStatusCode.OK,response.StatusCode);Assert.True(response.Headers.CacheControl!.NoStore);
            var html=WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());Assert.Contains("iyzico'dan doğrula",html);Assert.Contains("ReconcilePayment",html);Assert.DoesNotContain("review-http-b",html);}
        Assert.Equal(before,await RefundHttpDigest(host));
        for(var i=0;i<2;i++)using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.Second),"/Admin/ReservationManagement/ReconcilePayment",ReviewForm(a.Payment,a.Second)))
        {Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);Assert.Contains($"/{a.Second}#paymentHistory",response.Headers.Location!.OriginalString);}
        Assert.Equal(1,reader.Reads);Assert.Equal(("txn-"+a.Hotel.Host,"review-http-shared"),reader.Last);
        await using(var scope=host.Services.CreateAsyncScope()){
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(70,(await db.Reservations.SingleAsync(r=>r.Id==a.First)).PaidAmount);Assert.Equal(80,(await db.Reservations.SingleAsync(r=>r.Id==a.Second)).PaidAmount);
            var credit=await db.PaymentEntries.Where(e=>e.PaymentId==a.Payment).OrderBy(e=>e.ReservationId).ToListAsync();Assert.Equal(new decimal[]{20,80},credit.Select(e=>e.Amount));Assert.All(credit,e=>Assert.Equal(a.Hotel.Email,e.CreatedBy));
            Assert.Single(await db.NotificationOutbox.Where(n=>n.IdempotencyKey=="payment-confirmation:"+a.Payment).ToListAsync());Assert.Equal(51,(await db.Database.GetAppliedMigrationsAsync()).Count());Assert.False(db.Database.HasPendingModelChanges());
            Assert.Empty(await db.PaymentRefunds.ToListAsync());
        }
        Assert.DoesNotContain("ReconcilePayment",await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));
        await using(var scope=host.Services.CreateAsyncScope()){
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Hotel.Id);var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal("ReviewRequired",(await db.Payments.SingleAsync()).Status);Assert.Equal(50,(await db.Reservations.SingleAsync(r=>r.Id==b.First)).PaidAmount);Assert.Empty(await db.NotificationOutbox.Where(n=>n.IdempotencyKey.StartsWith("payment-confirmation:")).ToListAsync());
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentReviewHttpForeignUnrelatedAndMalformedContextCannotQueryProvider()
    {
        var reader=new ReviewHttpReader();await using var host=await ReviewHost(reader);var a=await ReviewHotelAsync(host,"review-invalid-a");var b=await ReviewHotelAsync(host,"review-invalid-b");
        using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);var before=await RefundHttpDigest(host);
        foreach(var (payment,room) in new[]{(b.Payment,a.First),(a.Payment,a.Unrelated),(a.Payment,b.First)})
            using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ReconcilePayment",ReviewForm(payment,room)))Assert.Equal(HttpStatusCode.NotFound,response.StatusCode);
        var malformed=ReviewForm(a.Payment,a.First);malformed["paymentId"]="not-an-id";
        using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ReconcilePayment",malformed))Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        using(var response=await owner.GetAsync("/Admin/ReservationManagement/ReconcilePayment"))Assert.Equal(HttpStatusCode.MethodNotAllowed,response.StatusCode);
        Assert.Equal(0,reader.Reads);Assert.Equal(before,await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentReviewHttpOwnerAdministratorStaffCsrfAnonymousAndReadOnlyLicenseRemainEnforced()
    {
        var reader=new ReviewHttpReader();await using var host=await ReviewHost(reader);var a=await ReviewHotelAsync(host,"review-access");using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);
        var before=await RefundHttpDigest(host);
        using(var response=await owner.PostAsync("/Admin/ReservationManagement/ReconcilePayment",new FormUrlEncodedContent(ReviewForm(a.Payment,a.First))))Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Administrator);var html=await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First));Assert.Contains("ReconcilePayment",html);
        var token=IsolatedSaasHost.Input(html,"__RequestVerificationToken");await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Staff);Assert.DoesNotContain("ReconcilePayment",await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));
        var form=ReviewForm(a.Payment,a.First);form["__RequestVerificationToken"]=token;
        using(var response=await owner.PostAsync("/Admin/ReservationManagement/ReconcilePayment",new FormUrlEncodedContent(form))){Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);Assert.Contains("AccessDenied",response.Headers.Location!.OriginalString);}
        using var anonymous=host.Client(a.Hotel.Host);AssertLoginChallenge(await anonymous.PostAsync("/Admin/ReservationManagement/ReconcilePayment",new FormUrlEncodedContent(form)));
        await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Owner);
        await using(var scope=host.Services.CreateAsyncScope()){
            var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();var platform=await db.Users.SingleAsync(u=>u.Email==IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Hotel.Id,new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40),DateOnly.FromDateTime(DateTime.Today).AddDays(-20),1000,SubscriptionState.Active,0,"Expired synthetic"),platform.Id);
        }
        using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ReconcilePayment",ReviewForm(a.Payment,a.First)))Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
        Assert.Equal(0,reader.Reads);Assert.Equal(before,await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("signature")][InlineData("mismatch")][InlineData("exception")]
    public async Task PaymentReviewHttpUntrustedOrUnavailableResultHasClearErrorAndNoFinancialWrite(string mode)
    {
        var reader=new ReviewHttpReader{Mode=mode};await using var host=await ReviewHost(reader);var a=await ReviewHotelAsync(host,"review-result-"+mode);using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);var before=await RefundHttpDigest(host);
        using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ReconcilePayment",ReviewForm(a.Payment,a.First)))Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);
        var html=WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));Assert.Contains("incelemede kaldı",html);Assert.Contains("ReconcilePayment",html);
        Assert.Equal(before,await RefundHttpDigest(host));Assert.Equal(1,reader.Reads);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentReviewHttpPriorReviewRefundHidesRequeryAndForgedPostCannotCredit()
    {
        var reader=new ReviewHttpReader();await using var host=await ReviewHost(reader);var a=await ReviewHotelAsync(host,"review-refund");
        await using(var scope=host.Services.CreateAsyncScope()){
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.PaymentRefunds.Add(new(){PaymentId=a.Payment,ReservationId=a.First,Provider="Iyzico",Type="ReviewRefund",Amount=100,Status="Failed"});await db.SaveChangesAsync();
        }
        using var owner=host.Client(a.Hotel.Host);await IsolatedSaasHost.LoginAsync(owner,a.Hotel.Email);Assert.DoesNotContain("ReconcilePayment",await IsolatedSaasHost.PageAsync(owner,RefundDetail(a.First)));var before=await RefundHttpDigest(host);
        using(var response=await IsolatedSaasHost.PostAsync(owner,RefundDetail(a.First),"/Admin/ReservationManagement/ReconcilePayment",ReviewForm(a.Payment,a.First)))Assert.Equal(HttpStatusCode.Redirect,response.StatusCode);
        Assert.Equal(0,reader.Reads);Assert.Equal(before,await RefundHttpDigest(host));
    }

    private sealed record ReviewHotel(Hotel Hotel,int First,int Second,int Unrelated,int Payment);
    private static Dictionary<string,string> ReviewForm(int payment,int room)=>new(){["paymentId"]=payment.ToString(),["reservationId"]=room.ToString()};
    private static Task<IsolatedSaasHost> ReviewHost(ReviewHttpReader reader)=>IsolatedSaasHost.StartAsync(restrictedDatabaseRole:true,configureServices:s=>{s.RemoveAll<IPaymentServiceFactory>();s.AddSingleton<IPaymentServiceFactory>(reader);});
    private static async Task<ReviewHotel> ReviewHotelAsync(IsolatedSaasHost host,string slug)
    {
        var hotel=await HotelAsync(host,slug);await using var scope=host.Services.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Reservation Row(decimal total,string group)=>new(){RoomId=hotel.Room,GuestName="Synthetic review",ExternalId=group,GuestCount=1,CheckInDate=Day,CheckOutDate=Day.AddDays(2),TotalPrice=total,Status=ReservationStatus.Pending};
        var a=Row(70,"GRP-D82-SAME-KEY");var b=Row(80,a.ExternalId!);var other=Row(300,"GRP-D82-OTHER");db.Reservations.AddRange(a,b,other);await db.SaveChangesAsync();
        PaymentLedger.Record(db,a,50,PaymentEntryKind.Collection,PaymentMethods.Cash,"cash");var p=new Payment{ReservationId=a.Id,Provider="Iyzico",ProviderTransactionId="txn-"+hotel.Host,ConversationId="review-http-shared",Status="ReviewRequired",Amount=100};db.Payments.Add(p);await db.SaveChangesAsync();return new(hotel,a.Id,b.Id,other.Id,p.Id);
    }
    private sealed class ReviewHttpReader:IPaymentService,IPaymentServiceFactory
    {
        public int Reads;public string? Mode;public (string,string) Last;
        public string ProviderName=>"Iyzico";public IPaymentService GetActiveProvider()=>this;
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request)=>throw new InvalidOperationException("No charge");
        public Task<PaymentResultDto> VerifyAsync(string token)=>throw new InvalidOperationException("No token");
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request)=>throw new InvalidOperationException("No refund");
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request)=>throw new InvalidOperationException("No cancel");
        public Task<PaymentResultDto> VerifyByPaymentIdAsync(string id,string cid){Reads++;Last=(id,cid);if(Mode=="exception")throw new HttpRequestException("synthetic timeout");return Task.FromResult(new PaymentResultDto{
            Success=true,SignatureVerified=Mode!="signature",ProviderTransactionId=id,ConversationId=cid,BasketId=Mode=="mismatch"?"foreign":cid,Currency="TRY",BasketAmount=100,PaidAmount=110});}
    }
}
