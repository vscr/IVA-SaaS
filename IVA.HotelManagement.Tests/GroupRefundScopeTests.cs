using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class RefundOutcomeTests
{
    [Fact]
    public async Task GroupRefundScopeUsesOnlySelectedPaymentAndKeepsCashAndOtherCards()
    {
        await using var db = Db(Memory()); var (payment, a, b) = await SeedGroupPaid(db);
        var other = new Payment { ReservationId = a.Id, Provider = "Iyzico", Amount = 50, Status = "Success", ConversationId = "other-card", ProviderTransactionId = "other-card" };
        db.Payments.Add(other); await db.SaveChangesAsync();
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", other.Id);
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.Cash, "test"); await db.SaveChangesAsync();
        var provider = new RefundScopeProvider(); var service = Service(db, provider);
        Assert.Equal(100, (await service.GetPaymentsAsync(a.Id)).Single(p => p.Id == payment.Id).RoomRefundableAmount);
        Assert.False((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 100.01m })).Success);
        Assert.Equal(0, provider.Calls);
        Assert.True((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 40 })).Success);
        Assert.Equal(160, a.PaidAmount); Assert.Equal(200, b.PaidAmount);
        Assert.True((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, Amount = 78 })).Success);
        Assert.Equal(142, a.PaidAmount); Assert.Equal(140, b.PaidAmount); // 60:200 of THIS payment -> 18:60
        Assert.Equal(50, await db.PaymentEntries.Where(e => e.PaymentId == other.Id).SumAsync(e => e.Amount));
        Assert.Equal(50, await db.PaymentEntries.Where(e => e.PaymentId == null).SumAsync(e => e.Amount));
        Assert.Equal(182, await db.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => e.Amount));
    }
    [Fact]
    public async Task GroupRefundScopeCancellationVisitsOnlyPaymentsCreditedToThatRoom()
    {
        await using var db = Db(Memory()); var (payment, a, b) = await SeedGroupPaid(db);
        Assert.True((await Service(db, new RefundScopeProvider()).RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 100 })).Success);
        var other = new Payment { ReservationId = b.Id, Provider = "Iyzico", Amount = 60, Status = "Success", ConversationId = "room-card", ProviderTransactionId = "room-card" };
        db.Payments.Add(other); await db.SaveChangesAsync(); PaymentLedger.Record(db, a, 60, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", other.Id);
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.Cash, "test"); await db.SaveChangesAsync();
        var provider = new RefundScopeProvider(); var result = await Service(db, provider).RefundAllForReservationAsync(a.Id, "127.0.0.1");
        Assert.True(result.Success, result.ErrorMessage); Assert.Equal(60, result.RefundedTotal); Assert.Equal(1, provider.Calls);
        Assert.Equal(50, a.PaidAmount); Assert.Equal(200, b.PaidAmount); Assert.Equal(other.Id, provider.Last!.PaymentId);
    }
    [Fact]
    public async Task GroupRefundScopeRejectsRoomCancelReviewAndUnlinkedLegacyRoom()
    {
        await using var db = Db(Memory()); var (payment, a, b) = await SeedGroupPaid(db);
        var provider = new RefundScopeProvider(); var service = Service(db, provider);
        foreach (var type in new[] { "Cancel", "ReviewRefund", "garbage" })
            Assert.False((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Type = type, Amount = 100 })).Success);
        db.PaymentEntries.RemoveRange(await db.PaymentEntries.ToListAsync()); await db.SaveChangesAsync();
        Assert.Equal(0, (await service.GetPaymentsAsync(a.Id)).Single().RoomRefundableAmount);
        Assert.False((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 100 })).Success);
        Assert.Equal(0, provider.Calls);
        Assert.True((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, Amount = 90 })).Success);
        Assert.Equal(70, a.PaidAmount); Assert.Equal(140, b.PaidAmount);
    }
    [Fact]
    public async Task GroupRefundScopeUnexpectedProviderAmountStaysUnknownWithoutDebitingOtherRoom()
    {
        await using var db = Db(Memory()); var (payment, a, b) = await SeedGroupPaid(db);
        var provider = new RefundScopeProvider { AppliedAmount = 110 }; var service = Service(db, provider);
        var result = await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 40 });
        Assert.True(result.OutcomeUnknown); Assert.False(result.Success); Assert.Equal(100, a.PaidAmount); Assert.Equal(200, b.PaidAmount);
        var refund = await db.PaymentRefunds.SingleAsync(); Assert.Equal(110, refund.Amount);
        Assert.False((await service.ResolveRefundAsync(refund.Id, true, "operator")).Success);
        Assert.Equal(0, payment.RefundedAmount); Assert.Equal(2, await db.PaymentEntries.CountAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundScopeSqlStaleContextCannotOverwriteCompletedRefund()
    {
        await WithRefundSql(async options => {
            await using var setup = Db(options); var (payment, a, _) = await SeedGroupPaid(setup);
            await using var stale = Db(options); await stale.Payments.Include(p => p.Reservation).SingleAsync();
            var provider = new RefundScopeProvider();
            await using (var first = Db(options)) Assert.True((await Service(first, provider).RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 60 })).Success);
            var result = await Service(stale, provider).RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 100 });
            Assert.False(result.Success); Assert.Equal(1, provider.Calls);
            await using var check = Db(options); Assert.Equal(60, (await check.Payments.SingleAsync()).RefundedAmount);
            Assert.Equal(40, (await check.Reservations.SingleAsync(r => r.Id == a.Id)).PaidAmount); Assert.Single(await check.PaymentRefunds.ToListAsync());
        });
    }
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundScopeSqlDifferentPaymentsAndInterveningCashCollectionKeepEveryCent()
    {
        await WithRefundSql(async options => {
            await using var setup = Db(options); var (payment, a, b) = await SeedGroupPaid(setup);
            var other = new Payment { ReservationId = a.Id, Provider = "Iyzico", Amount = 50, Status = "Success", ConversationId = "parallel", ProviderTransactionId = "parallel" };
            setup.Payments.Add(other); await setup.SaveChangesAsync();
            PaymentLedger.Record(setup, a, 50, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", other.Id); await setup.SaveChangesAsync();
            var barrier = new RefundBarrier(2); var provider = new RefundScopeProvider { Barrier = barrier };
            await using var one = Db(options); await using var two = Db(options);
            var first = Service(one, provider).RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 40 });
            var second = Service(two, provider).RefundPaymentAsync(new() { PaymentId = other.Id, TargetReservationId = a.Id, Amount = 20 });
            await barrier.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using (var cash = Db(options))
            {
                var row = await cash.Reservations.SingleAsync(r => r.Id == a.Id);
                PaymentLedger.Record(cash, row, 10, PaymentEntryKind.Collection, PaymentMethods.Cash, "operator"); await cash.SaveChangesAsync();
            }
            barrier.Release.TrySetResult();
            var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20)); Assert.All(results, r => Assert.True(r.Success, r.ErrorMessage));
            await using var check = Db(options); Assert.Equal(100, (await check.Reservations.SingleAsync(r => r.Id == a.Id)).PaidAmount);
            Assert.Equal(200, (await check.Reservations.SingleAsync(r => r.Id == b.Id)).PaidAmount);
            Assert.Equal(300, await check.PaymentEntries.SumAsync(e => e.Amount)); Assert.Equal(2, provider.Calls);
            Assert.Equal(2, await check.PaymentRefunds.CountAsync(r => r.Status == "Success"));
        });
    }
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundScopeSqlResultFailureRetainsIntentAndOperatorCanApplyOnce()
    {
        await WithRefundSql(async options => {
            await using var setup = Db(options); var (payment, a, b) = await SeedGroupPaid(setup);
            await setup.Database.ExecuteSqlRawAsync("CREATE FUNCTION reject_refund_result() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN IF NEW.\"Status\" = 'Success' THEN RAISE EXCEPTION 'Synthetic refund result failure'; END IF; RETURN NEW; END $$; CREATE TRIGGER reject_refund_result BEFORE UPDATE ON \"PaymentRefunds\" FOR EACH ROW EXECUTE FUNCTION reject_refund_result();");
            var provider = new RefundScopeProvider();
            await using (var request = Db(options))
            {
                var outcome = await Service(request, provider).RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 40 });
                Assert.True(outcome.OutcomeUnknown); Assert.False(outcome.Success);
            }
            await using var check = Db(options); var refund = await check.PaymentRefunds.SingleAsync();
            Assert.Equal("Pending", refund.Status); Assert.Equal(RefundStates.PaymentRefunding, (await check.Payments.SingleAsync()).Status);
            Assert.Equal(100, (await check.Reservations.SingleAsync(r => r.Id == a.Id)).PaidAmount); Assert.Equal(200, (await check.Reservations.SingleAsync(r => r.Id == b.Id)).PaidAmount);
            Assert.Equal(2, await check.PaymentEntries.CountAsync()); Assert.Equal(1, provider.Calls);
            Assert.False((await Service(check, provider).RefundPaymentAsync(new() { PaymentId = payment.Id, Amount = 40 })).Success); Assert.Equal(1, provider.Calls);
            await check.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_refund_result ON \"PaymentRefunds\"; DROP FUNCTION reject_refund_result();");
            refund.CreatedAt = DateTime.UtcNow - RefundStates.StuckAfter - TimeSpan.FromMinutes(1); await check.SaveChangesAsync();
            Assert.True((await Service(check, provider).ResolveRefundAsync(refund.Id, true, "operator")).Success);
            Assert.False((await Service(check, provider).ResolveRefundAsync(refund.Id, true, "operator")).Success);
            Assert.Equal(60, (await check.Reservations.SingleAsync(r => r.Id == a.Id)).PaidAmount);
            Assert.Equal(200, (await check.Reservations.SingleAsync(r => r.Id == b.Id)).PaidAmount); Assert.Equal(1, provider.Calls);
        });
    }
    [Fact]
    public async Task GroupRefundScopeFxClosureCannotLeaveAnotherRoomShareBehind()
    {
        foreach (var otherShare in new[] { 0m, .14m })
        {
            await using var db = Db(Memory()); var (payment, a, b) = await SeedGroupPaid(db);
            db.PaymentEntries.RemoveRange(await db.PaymentEntries.ToListAsync());
            a.PaidAmount = 0; b.PaidAmount = 0;
            payment.Amount = 3; payment.Currency = "USD"; payment.ExchangeRateToTry = 33.333333m;
            PaymentLedger.Record(db, a, 100.14m - otherShare, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", payment.Id);
            PaymentLedger.Record(db, b, otherShare, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", payment.Id);
            await db.SaveChangesAsync(); var provider = new RefundScopeProvider(); var service = Service(db, provider);
            Assert.Equal(otherShare == 0 ? 3m : 2.99m, (await service.GetPaymentsAsync(a.Id)).Single().RoomRefundableAmount);
            var room = await service.RefundPaymentAsync(new() { PaymentId = payment.Id, TargetReservationId = a.Id, Amount = 3 });
            Assert.Equal(otherShare == 0, room.Success);
            if (otherShare > 0)
            {
                Assert.Equal(0, provider.Calls);
                Assert.True((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, Amount = 3 })).Success);
            }
            Assert.Equal(0, a.PaidAmount); Assert.Equal(0, b.PaidAmount); Assert.Equal(3, payment.RefundedAmount);
            Assert.Equal(0, await db.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => e.Amount));
        }
    }

    [Fact]
    public async Task GroupRefundScopeReviewMismatchKeepsUnrefundedRemainderAvailableForReconciliation()
    {
        await using var db = Db(Memory()); var payment = await SeedLateUnappliedPayment(db);
        var provider = new RefundScopeProvider { AppliedAmount = 100 }; var service = Service(db, provider);
        var first = await service.RefundPaymentAsync(new() { PaymentId = payment.Id, Type = "ReviewRefund", Amount = 300 });
        Assert.True(first.OutcomeUnknown); Assert.False(first.Success);
        var refund = await db.PaymentRefunds.SingleAsync(); Assert.Equal(100, refund.Amount);
        Assert.True((await service.ResolveRefundAsync(refund.Id, true, "operator")).Success);
        Assert.Equal("ReviewRequired", payment.Status); Assert.Equal(100, payment.RefundedAmount);
        provider.AppliedAmount = null;
        Assert.True((await service.RefundPaymentAsync(new() { PaymentId = payment.Id, Type = "ReviewRefund", Amount = 200 })).Success);
        Assert.Equal("ReviewRefunded", payment.Status); Assert.Equal(300, payment.RefundedAmount);
        Assert.Equal(0, payment.Reservation.PaidAmount); Assert.Empty(await db.PaymentEntries.ToListAsync());
    }

    private static async Task WithRefundSql(Func<DbContextOptions<ApplicationDbContext>, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = Db(options);
        try
        {
            await db.Database.MigrateAsync(); db.Tenants.Add(new Tenant { Id = A, Slug = "refund-test", Name = "Refund test", IsActive = true }); await db.SaveChangesAsync();
            await test(options);
        }
        finally { if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException(); await db.Database.EnsureDeletedAsync(); }
    }
    private sealed class RefundBarrier(int count)
    {
        private int remaining = count;
        public readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task Wait()
        {
            if (Interlocked.Decrement(ref remaining) == 0) Arrived.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
    }
    private sealed class RefundScopeProvider : IPaymentService, IPaymentServiceFactory
    {
        public int Calls; public decimal? AppliedAmount; public RefundBarrier? Barrier; public PaymentRefundRequestDto? Last;
        public string ProviderName => "Iyzico"; public IPaymentService GetActiveProvider() => this;
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request) => throw new NotSupportedException();
        public Task<PaymentResultDto> VerifyAsync(string token) => throw new NotSupportedException();
        public async Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request)
        {
            Interlocked.Increment(ref Calls); Last = request;
            if (Barrier != null) await Barrier.Wait();
            return new() { Success = true, Amount = AppliedAmount ?? request.Amount, Currency = request.Currency };
        }
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => RefundAsync(request);
    }
}
