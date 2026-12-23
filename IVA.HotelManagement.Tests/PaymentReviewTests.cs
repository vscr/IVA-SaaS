using System.Security.Cryptography;
using System.Text;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PaymentReviewTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "review", "Review");
        public TenantRole? Role => null; public string? UserId => null;
    }
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? tenant = null) => new(options, new Context(tenant ?? A));
    private static PaymentManagementService Service(ApplicationDbContext db, Reader provider) => new(db, provider,
        NullLogger<PaymentManagementService>.Instance, new TenantAvailabilityCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId))), new NotificationOutboxService(db));
    private static async Task<Payment> Seed(ApplicationDbContext db, string cid = "review-a")
    {
        var room = new Room { Name = "Review", RoomCode = Guid.NewGuid().ToString("N")[..10] };
        var payment = new Payment { Reservation = new Reservation { Room = room, GuestName = "Synthetic", TotalPrice = 100,
            CheckInDate = DateTime.Today.AddDays(2), CheckOutDate = DateTime.Today.AddDays(3), GuestCount = 1 },
            Provider = "Iyzico", Status = "ReviewRequired", Amount = 100, ConversationId = cid, ProviderTransactionId = "txn-"+cid };
        db.Payments.Add(payment); await db.SaveChangesAsync(); return payment;
    }
    private sealed class Reader : IPaymentService, IPaymentServiceFactory
    {
        public string ProviderName { get; set; } = "Iyzico"; public IPaymentService GetActiveProvider() => this;
        public int Reads, Refunds; public bool Throw; public Action<PaymentResultDto>? Alter;
        public Barrier? Gate;
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request) => throw new InvalidOperationException("No new charge");
        public Task<PaymentResultDto> VerifyAsync(string token) => throw new InvalidOperationException("No raw token");
        public async Task<PaymentResultDto> VerifyByPaymentIdAsync(string id, string cid)
        {
            Interlocked.Increment(ref Reads); if (Gate != null) await Gate.Wait(); if (Throw) throw new HttpRequestException("synthetic timeout");
            var result = new PaymentResultDto { Success = true, SignatureVerified = true, ProviderTransactionId = id,
                ConversationId = cid, BasketId = cid, Currency = "TRY", BasketAmount = 100, PaidAmount = 110 };
            Alter?.Invoke(result); return result;
        }
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request)
        { Interlocked.Increment(ref Refunds); return Task.FromResult(new PaymentRefundResultDto { Success = true, Amount = request.Amount }); }
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => throw new InvalidOperationException("No cancel");
    }
    private sealed class Barrier(int count)
    {
        private int left = count;
        public TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task Wait() { if (Interlocked.Decrement(ref left) == 0) Arrived.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(25)); }
    }

    [Fact]
    public async Task PaymentReviewCreditsBasketOnceWithActorAndDurableOutboxAndPreservesCash()
    {
        await using var db = Db(Memory()); var p = await Seed(db); p.Reservation.TotalPrice = 170;
        PaymentLedger.Record(db, p.Reservation, 20, PaymentEntryKind.Collection, PaymentMethods.Cash, "cash"); await db.SaveChangesAsync();
        var reader = new Reader(); var service = Service(db, reader);
        Assert.True((await service.GetPaymentsAsync(p.ReservationId)).Single().CanReconcileReview);
        Assert.True((await service.ReconcileReviewRequiredAsync(p.Id, p.ReservationId, "operator")).Success);
        Assert.True((await service.ReconcileReviewRequiredAsync(p.Id, p.ReservationId, "operator")).Success);
        Assert.Equal(1, reader.Reads); Assert.Equal(0, reader.Refunds); Assert.Equal(120, p.Reservation.PaidAmount);
        Assert.Equal(ReservationStatus.Confirmed, p.Reservation.Status); Assert.Equal("Success", p.Status);
        var line = await db.PaymentEntries.SingleAsync(e => e.PaymentId == p.Id); Assert.Equal(100, line.Amount); Assert.Equal("operator", line.CreatedBy);
        Assert.Single(await db.NotificationOutbox.ToListAsync()); Assert.Null(p.RawResponse);
        Assert.False((await service.GetPaymentsAsync(p.ReservationId)).Single().CanReconcileReview);
    }

    [Fact]
    public async Task PaymentReviewGroupUsesCurrentOutstandingSharesAndOtherRoomContext()
    {
        await using var db = Db(Memory()); var p = await Seed(db); var a = p.Reservation; a.TotalPrice = 70; a.ExternalId = "GRP-review";
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.Cash, "cash");
        var b = new Reservation { Room = a.Room, GuestName = "B", ExternalId = a.ExternalId, TotalPrice = 80 };
        var c = new Reservation { Room = a.Room, GuestName = "C", ExternalId = a.ExternalId, TotalPrice = 300, Status = ReservationStatus.Cancelled };
        db.Reservations.AddRange(b,c); await db.SaveChangesAsync();
        Assert.True((await Service(db,new()).ReconcileReviewRequiredAsync(p.Id,b.Id,"group operator")).Success);
        Assert.Equal(70,a.PaidAmount); Assert.Equal(80,b.PaidAmount); Assert.Equal(0,c.PaidAmount); Assert.Equal(ReservationStatus.Cancelled,c.Status);
        Assert.Equal(new decimal[] {20,80},await db.PaymentEntries.Where(e=>e.PaymentId==p.Id).OrderBy(e=>e.ReservationId).Select(e=>e.Amount).ToArrayAsync());
        Assert.Equal(NotificationOutboxKind.GroupReservation,(await db.NotificationOutbox.SingleAsync()).Kind);
    }

    [Theory]
    [InlineData("signature")][InlineData("failure")][InlineData("transaction")][InlineData("conversation")][InlineData("basket")]
    [InlineData("currency")][InlineData("price")][InlineData("underpaid")][InlineData("item")]
    public async Task PaymentReviewMismatchLeavesEveryStoredFieldUnchanged(string field)
    {
        await using var db=Db(Memory());var p=await Seed(db); if(field=="item")p.ProviderPaymentTransactionId="item-original";
        await db.SaveChangesAsync();var error=p.ErrorMessage;var updated=p.UpdatedAt;
        var reader=new Reader {Alter=r=> {switch(field) {
            case "signature":r.SignatureVerified=false;break;case "failure":r.Success=false;break;case "transaction":r.ProviderTransactionId="foreign";break;
            case "conversation":r.ConversationId="foreign";break;case "basket":r.BasketId="foreign";break;case "currency":r.Currency="EUR";break;
            case "price":r.BasketAmount=99;break;case "underpaid":r.PaidAmount=99;break;case "item":r.ProviderPaymentTransactionId="different";break;
        }}};
        Assert.False((await Service(db,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);
        Assert.Equal(1,reader.Reads);Assert.Equal(0,reader.Refunds);Assert.Equal("ReviewRequired",p.Status);Assert.Equal(updated,p.UpdatedAt);Assert.Equal(error,p.ErrorMessage);
        Assert.Equal(0,p.Reservation.PaidAmount);Assert.Empty(await db.PaymentEntries.ToListAsync());Assert.Empty(await db.NotificationOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("Pending")][InlineData("Failed")][InlineData("Refunding")][InlineData("RefundUnknown")][InlineData("ReviewRefunded")]
    [InlineData("provider")][InlineData("active-provider")][InlineData("partial-refund")][InlineData("refund-Failed")]
    [InlineData("refund-Pending")][InlineData("refund-Unknown")][InlineData("credited")][InlineData("zero-entry")]
    public async Task PaymentReviewIneligibleOrRefundHistoryNeverQueriesProvider(string reason)
    {
        await using var db=Db(Memory());var p=await Seed(db);var reader=new Reader();
        if(reason=="provider")p.Provider="Other";
        else if(reason=="active-provider")reader.ProviderName="Other";
        else if(reason=="partial-refund")p.RefundedAmount=1;
        else if(reason.StartsWith("refund-"))db.PaymentRefunds.Add(new PaymentRefund{PaymentId=p.Id,ReservationId=p.ReservationId,Status=reason[7..],Provider="Iyzico",Amount=100});
        else if(reason is "credited" or "zero-entry")db.PaymentEntries.Add(new PaymentEntry{ReservationId=p.ReservationId,PaymentId=p.Id,Amount=reason=="credited"?100:0,Method=PaymentMethods.CreditCard,Kind=PaymentEntryKind.Collection});
        else p.Status=reason;
        await db.SaveChangesAsync();var status=p.Status;
        Assert.False((await Service(db,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);
        Assert.Equal(0,reader.Reads);Assert.Equal(0,reader.Refunds);Assert.Equal(status,p.Status);Assert.Equal(0,p.Reservation.PaidAmount);Assert.Empty(await db.NotificationOutbox.ToListAsync());
        if(reason!="active-provider")Assert.False((await Service(db,reader).GetPaymentsAsync(p.ReservationId)).Single().CanReconcileReview);
    }

    [Fact]
    public async Task PaymentReviewForeignTenantAndUnrelatedContextNeverReachProvider()
    {
        var options=Memory();await using var db=Db(options);var p=await Seed(db);var other=await Seed(db,"review-other");var reader=new Reader();
        Assert.False((await Service(db,reader).ReconcileReviewRequiredAsync(p.Id,other.ReservationId,"operator")).Success);
        await using var foreign=Db(options,B);var f=await Seed(foreign,"review-a");
        Assert.False((await Service(foreign,reader).ReconcileReviewRequiredAsync(p.Id,f.ReservationId,"operator")).Success);
        Assert.Equal(0,reader.Reads);Assert.Empty(await db.PaymentEntries.ToListAsync());Assert.Empty(await foreign.PaymentEntries.ToListAsync());
    }

    [Fact]
    public async Task PaymentReviewTemporaryQueryFailureCanRetryWithoutIntermediateDatabaseWrite()
    {
        await using var db=Db(Memory());var p=await Seed(db);var before=p.UpdatedAt;var reader=new Reader{Throw=true};var service=Service(db,reader);
        Assert.False((await service.ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);Assert.Equal(before,p.UpdatedAt);Assert.Equal("ReviewRequired",p.Status);
        reader.Throw=false;Assert.True((await service.ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);Assert.Equal(2,reader.Reads);Assert.Equal(0,reader.Refunds);
        Assert.Equal(100,p.Reservation.PaidAmount);Assert.Single(await db.NotificationOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("cancelled")][InlineData("checked-out")][InlineData("no-show")][InlineData("insufficient")]
    public async Task PaymentReviewClosedOrInsufficientReservationStaysUncredited(string reason)
    {
        await using var db=Db(Memory());var p=await Seed(db);
        if(reason=="insufficient")p.Reservation.TotalPrice=20;else p.Reservation.Status=reason=="cancelled"?ReservationStatus.Cancelled:reason=="checked-out"?ReservationStatus.CheckedOut:ReservationStatus.NoShow;
        await db.SaveChangesAsync();var state=p.Reservation.Status;var reader=new Reader();
        Assert.False((await Service(db,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);
        Assert.Equal("ReviewRequired",p.Status);Assert.Equal(state,p.Reservation.Status);Assert.Equal(0,p.Reservation.PaidAmount);
        Assert.Equal(0,reader.Refunds);Assert.Empty(await db.PaymentEntries.ToListAsync());Assert.Empty(await db.NotificationOutbox.ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)][InlineData(true)]
    public async Task PaymentReviewSqlParallelQueriesCreditOnlyOneBasket(bool differentPayments)
    {
        await Sql(async options=>{
            await using var setup=Db(options);var p=await Seed(setup);var second=p.Id;
            if(differentPayments){var q=new Payment{ReservationId=p.ReservationId,Provider="Iyzico",Status="ReviewRequired",Amount=100,ConversationId="review-b",ProviderTransactionId="txn-review-b"};setup.Payments.Add(q);await setup.SaveChangesAsync();second=q.Id;}
            var gate=new Barrier(2);var reader=new Reader{Gate=gate};await using var a=Db(options);await using var b=Db(options);
            var one=Service(a,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"one");var two=Service(b,reader).ReconcileReviewRequiredAsync(second,p.ReservationId,"two");
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(20));gate.Release.TrySetResult();var results=await Task.WhenAll(one,two);
            if(differentPayments)Assert.Single(results.Where(x=>x.Success));else Assert.All(results,x=>Assert.True(x.Success));
            await using var check=Db(options);Assert.Equal(100,(await check.Reservations.SingleAsync()).PaidAmount);Assert.Single(await check.NotificationOutbox.ToListAsync());
            Assert.Single(await check.PaymentEntries.ToListAsync());Assert.Equal(1,await check.Payments.CountAsync(x=>x.Status=="Success"));Assert.Equal(2,reader.Reads);Assert.Equal(0,reader.Refunds);
        });
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("cash")][InlineData("cancel")][InlineData("refund")][InlineData("group")]
    public async Task PaymentReviewSqlProviderPauseAllowsCashStatusAndReviewRefundToWin(string operation)
    {
        await Sql(async options=>{
            await using var setup=Db(options);var p=await Seed(setup);var gate=new Barrier(1);var reader=new Reader{Gate=gate};await using var db=Db(options);
            var pending=Service(db,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator");await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await using(var other=Db(options)){
                if(operation=="refund")Assert.True((await Service(other,reader).RefundPaymentAsync(new(){PaymentId=p.Id,Type="ReviewRefund",Amount=100})).Success);
                else {var row=await other.Reservations.SingleAsync();if(operation=="cash")PaymentLedger.Record(other,row,50,PaymentEntryKind.Collection,PaymentMethods.Cash,"cash");
                    else if(operation=="group"){row.ExternalId="GRP-moved";other.Reservations.Add(new Reservation{RoomId=row.RoomId,GuestName="New member",ExternalId=row.ExternalId,TotalPrice=500});}
                    else row.Status=ReservationStatus.Cancelled;await other.SaveChangesAsync().WaitAsync(TimeSpan.FromSeconds(5));}
            }
            gate.Release.TrySetResult();Assert.False((await pending).Success);await using var check=Db(options);var stored=await check.Payments.SingleAsync();var reservation=await check.Reservations.SingleAsync(r=>r.Id==p.ReservationId);
            Assert.Equal(operation=="cash"?50:0,reservation.PaidAmount);Assert.Equal(operation=="refund"?"ReviewRefunded":"ReviewRequired",stored.Status);
            Assert.Equal(operation=="refund"?1:0,reader.Refunds);Assert.Empty(await check.NotificationOutbox.ToListAsync());Assert.Equal(operation=="cash"?1:0,await check.PaymentEntries.CountAsync());
        });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PaymentReviewSqlFailedSettlementRollsBackLedgerAndOutboxThenRetriesSafely()
    {
        await Sql(async options=>{
            await using var setup=Db(options);var p=await Seed(setup);
            await setup.Database.ExecuteSqlRawAsync("CREATE FUNCTION d82_reject_credit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.\"Status\"='Success' THEN RAISE EXCEPTION 'D82 synthetic final save'; END IF; RETURN NEW; END $$; CREATE TRIGGER d82_reject_credit BEFORE UPDATE ON \"Payments\" FOR EACH ROW EXECUTE FUNCTION d82_reject_credit()");
            var reader=new Reader();await using(var first=Db(options))Assert.False((await Service(first,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);
            await using(var check=Db(options)){Assert.Equal("ReviewRequired",(await check.Payments.SingleAsync()).Status);Assert.Equal(0,(await check.Reservations.SingleAsync()).PaidAmount);Assert.Empty(await check.PaymentEntries.ToListAsync());Assert.Empty(await check.NotificationOutbox.ToListAsync());}
            await setup.Database.ExecuteSqlRawAsync("DROP TRIGGER d82_reject_credit ON \"Payments\"; DROP FUNCTION d82_reject_credit()");
            await using(var retry=Db(options))Assert.True((await Service(retry,reader).ReconcileReviewRequiredAsync(p.Id,p.ReservationId,"operator")).Success);
            await using(var check=Db(options)){Assert.Equal(100,(await check.Reservations.SingleAsync()).PaidAmount);Assert.Single(await check.PaymentEntries.ToListAsync());Assert.Single(await check.NotificationOutbox.ToListAsync());}
            Assert.Equal(2,reader.Reads);Assert.Equal(0,reader.Refunds);
        });
    }
    private static async Task Sql(Func<DbContextOptions<ApplicationDbContext>,Task> work)
    {
        var name="IVA_TenantIsolation_D82_"+Guid.NewGuid().ToString("N");var options=new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={name};Username=postgres;Password=postgres").Options;
        await using var setup=Db(options);try{await setup.Database.MigrateAsync();setup.Tenants.Add(new Tenant{Id=A,Slug="legacy-hotel",Name="Review",IsActive=true});await setup.SaveChangesAsync();await work(options);}
        finally{Assert.StartsWith("IVA_TenantIsolation_D82_",name);await setup.Database.EnsureDeletedAsync();}
    }

    [Theory]
    [InlineData("valid")][InlineData("signature")][InlineData("missing-signature")][InlineData("status")][InlineData("payment-status")]
    [InlineData("fraud-review")][InlineData("fraud-rejected")][InlineData("fraud-missing")][InlineData("price")][InlineData("paid")][InlineData("basket")][InlineData("conversation")]
    public void PaymentReviewDetailSignatureUsesOfficialOrderAndFailsClosed(string change)
    {
        var response=new Iyzipay.Model.Payment{Status="success",PaymentStatus="SUCCESS",FraudStatus=1,PaymentId="22416032",Currency="TRY",BasketId="basketId",ConversationId="conversationId",Price="10.50",PaidPrice="10.5",
            Signature="836c3a6c8db86c81043f2ca74edb13518b54a813f454f8dd762f0dd658610173"};
        const string secret="sandbox-qaIiLIxhjMgx3LSKIVvp6j17NunHOFtD"; // public official HMAC test vector; no account credentials
        switch(change){case "signature":response.Signature=new string('0',64);break;case "missing-signature":response.Signature=null;break;case "status":response.Status="failure";break;
            case "payment-status":response.PaymentStatus="FAILURE";break;case "fraud-review":response.FraudStatus=0;break;case "fraud-rejected":response.FraudStatus=-1;break;case "fraud-missing":response.FraudStatus=null;break;
            case "price":response.Price="10.51";break;case "paid":response.PaidPrice="invalid";break;case "basket":response.BasketId="other";break;case "conversation":response.ConversationId="other";break;}
        var result=PaymentVerification.ReadPayment(response,secret);Assert.Equal(change=="valid",result.Success);
        if(change=="valid"){Assert.True(result.SignatureVerified);Assert.Equal(10.5m,result.BasketAmount);Assert.Equal(10.5m,result.PaidAmount);Assert.Equal("conversationId",result.ConversationId);}
    }
}
