using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("room", "80,00", 120, 200)]
    [InlineData("group", "90,00", 170, 140)]
    [InlineData("room", "12.50", 187.50, 200)]
    public async Task GroupRefundHttpScopeChangesOnlySelectedCardShares(string scopeName, string amount, decimal firstPaid, decimal secondPaid)
    {
        var provider = new RefundHttpProvider(); await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "refund-http-a"); var b = await RefundHotelAsync(host, "refund-http-b");
        using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var before = await RefundHttpDigest(host);
        using (var response = await owner.GetAsync(RefundDetail(a.First)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl!.NoStore);
            var html = await response.Content.ReadAsStringAsync(); var form = RefundHtmlForm(html, a.Payment);
            Assert.Contains("data-room-max=\"100.00\"", form); Assert.Contains("data-group-max=\"300.00\"", form);
            Assert.Contains("value=\"100,00\"", form); Assert.Contains("name=\"Scope\"", form);
            Assert.Contains("Yalnız bu odanın payından", WebUtility.HtmlDecode(form));
            Assert.Contains("reservation-refund.js", html); Assert.DoesNotContain("<script>refund</script>", html);
            Assert.DoesNotContain("refund-http-b", html);
        }
        var secondHtml = await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.Second));
        Assert.Contains("data-room-max=\"200.00\"", RefundHtmlForm(secondHtml, a.Payment));
        Assert.Contains("data-room-max=\"0.00\"", RefundHtmlForm(secondHtml, a.OtherPayment));
        Assert.Equal(before, await RefundHttpDigest(host));
        using (var posted = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.First), "/Admin/ReservationManagement/RefundPayment", RefundHttpForm(a, scopeName, amount)))
            Assert.Equal(HttpStatusCode.Redirect, posted.StatusCode);
        Assert.Equal(1, provider.Calls); Assert.Equal(scopeName == "room" ? a.First : null, provider.Last!.TargetReservationId);
        await using (var data = host.Services.CreateAsyncScope())
        {
            await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(firstPaid, (await db.Reservations.SingleAsync(r => r.Id == a.First)).PaidAmount);
            Assert.Equal(secondPaid, (await db.Reservations.SingleAsync(r => r.Id == a.Second)).PaidAmount);
            Assert.Equal(50, await db.PaymentEntries.Where(e => e.PaymentId == a.OtherPayment).SumAsync(e => e.Amount));
            Assert.Equal(50, await db.PaymentEntries.Where(e => e.PaymentId == null).SumAsync(e => e.Amount));
            var refund = await db.PaymentRefunds.SingleAsync(); Assert.Equal(scopeName == "room" ? "RoomRefund" : "Refund", refund.Type);
            Assert.Equal(a.First, refund.ReservationId); Assert.Equal("<script>refund</script>", refund.Description);
            Assert.Equal(51,(await db.Database.GetAppliedMigrationsAsync()).Count()); Assert.False(db.Database.HasPendingModelChanges());
            foreach (var row in await db.Reservations.ToListAsync())
                Assert.Equal(row.PaidAmount, await db.PaymentEntries.Where(e => e.ReservationId == row.Id).SumAsync(e => e.Amount));
        }
        var history = await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.Second));
        Assert.Contains(scopeName == "room" ? $"Yalnız oda #{a.First}" : "Grup ödemesi", WebUtility.HtmlDecode(history));
        await using (var data = host.Services.CreateAsyncScope())
        {
            await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Hotel.Id);
            var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Empty(await db.PaymentRefunds.ToListAsync());
            Assert.Equal(200, (await db.Reservations.SingleAsync(r => r.Id == b.First)).PaidAmount);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundHttpRejectsForeignUnrelatedInvalidAndExcessScopeBeforeProvider()
    {
        var provider = new RefundHttpProvider(); await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "refund-invalid-a"); var b = await RefundHotelAsync(host, "refund-invalid-b");
        using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var before = await RefundHttpDigest(host);
        foreach (var bad in new[] { "foreign-payment", "other-group", "scope", "missing-scope", "room-cancel", "room-review", "excess", "bad-amount", "bad-type", "unrelated-context" })
        {
            var form = RefundHttpForm(a, "room", "40,00");
            switch (bad)
            {
                case "foreign-payment": form["PaymentId"] = b.Payment.ToString(); break;
                case "other-group": form["PaymentId"] = a.UnrelatedPayment.ToString(); break;
                case "scope": form["Scope"] = "all-hotels"; break;
                case "missing-scope": form.Remove("Scope"); break;
                case "room-cancel": form["Type"] = "Cancel"; break;
                case "room-review": form["Type"] = "ReviewRefund"; break;
                case "excess": form["AmountText"] = "100,01"; break;
                case "bad-amount": form["AmountText"] = "1e3"; break;
                case "bad-type": form["Type"] = "bad"; break;
                case "unrelated-context": form["ReservationId"] = a.Unrelated.ToString(); break;
            }
            using var response = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.First), "/Admin/ReservationManagement/RefundPayment", form);
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Redirect, HttpStatusCode.NotFound });
        }
        Assert.Equal(0, provider.Calls); Assert.Equal(before, await RefundHttpDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GroupRefundHttpUnknownDecisionPreservesRoomScopeAndCannotBeAppliedTwice(bool applied)
    {
        var provider = new RefundHttpProvider { Throw = true }; await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "refund-unknown");
        using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var form = RefundHttpForm(a, "room", "40,00"); form["ReservationId"] = a.Second.ToString();
        using (var result = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.Second), "/Admin/ReservationManagement/RefundPayment", form)) Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        using (var retry = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.Second), "/Admin/ReservationManagement/RefundPayment", RefundHttpForm(a, "group", "40,00"))) Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
        Assert.Equal(1, provider.Calls);
        int refundId;
        await using (var data = host.Services.CreateAsyncScope())
        {
            await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.PaymentRefunds.SingleAsync(); refundId = row.Id;
            Assert.Equal("RoomRefund", row.Type); Assert.Equal(a.Second, row.ReservationId); Assert.Equal(RefundStates.Unknown, row.Status);
            Assert.Equal(200, (await db.Reservations.SingleAsync(r => r.Id == a.First)).PaidAmount);
        }
        var decision = new Dictionary<string, string> { ["reservationId"] = a.Unrelated.ToString(), ["refundId"] = refundId.ToString(), ["applied"] = applied.ToString() };
        using (var wrong = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.Unrelated), "/Admin/ReservationManagement/ResolveRefund", decision)) Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        decision["reservationId"] = a.Second.ToString();
        for (var i = 0; i < 2; i++)
            using (var result = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.Second), "/Admin/ReservationManagement/ResolveRefund", decision)) Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        await using (var data = host.Services.CreateAsyncScope())
        {
            await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(200, (await db.Reservations.SingleAsync(r => r.Id == a.First)).PaidAmount);
            Assert.Equal(applied ? 160 : 200, (await db.Reservations.SingleAsync(r => r.Id == a.Second)).PaidAmount);
            Assert.Equal(applied ? 40 : 0, (await db.Payments.SingleAsync(p => p.Id == a.Payment)).RefundedAmount);
            Assert.NotNull((await db.PaymentRefunds.SingleAsync()).ResolvedAt); Assert.Equal(1, provider.Calls);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundHttpSameDayCancellationCoversWholeCardAndPreservesOtherPayments()
    {
        var provider = new RefundHttpProvider(); await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "refund-cancel"); using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var form = RefundHttpForm(a, "group", "300.00"); form["Type"] = "Cancel";
        using (var response = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.Second), "/Admin/ReservationManagement/RefundPayment", form)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(1, provider.Cancels); Assert.Null(provider.Last!.TargetReservationId);
        await using var data = host.Services.CreateAsyncScope(); await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
        var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>(); Assert.Equal(100, (await db.Reservations.SingleAsync(r => r.Id == a.First)).PaidAmount);
        Assert.Equal(0, (await db.Reservations.SingleAsync(r => r.Id == a.Second)).PaidAmount); Assert.Equal(300, (await db.Payments.SingleAsync(p => p.Id == a.Payment)).RefundedAmount);
        Assert.Equal("Cancel", (await db.PaymentRefunds.SingleAsync()).Type);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GroupRefundHttpOwnerAdministratorStaffCsrfAndReadOnlyLicenseRemainEnforced()
    {
        var provider = new RefundHttpProvider(); await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "refund-access"); using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var before = await RefundHttpDigest(host);
        using (var csrf = await owner.PostAsync("/Admin/ReservationManagement/RefundPayment", new FormUrlEncodedContent(RefundHttpForm(a, "room", "40,00")))) Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Administrator);
        var html = await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.First)); Assert.Contains("İade kapsamı", WebUtility.HtmlDecode(html));
        var token = IsolatedSaasHost.Input(html, "__RequestVerificationToken"); await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Staff);
        Assert.DoesNotContain("name=\"Scope\"", await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.First)));
        var form = RefundHttpForm(a, "room", "40,00"); form["__RequestVerificationToken"] = token;
        using (var denied = await owner.PostAsync("/Admin/ReservationManagement/RefundPayment", new FormUrlEncodedContent(form)))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using var anonymous = host.Client(a.Hotel.Host); AssertLoginChallenge(await anonymous.GetAsync(RefundDetail(a.First)));
        await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Owner);
        await using (var data = host.Services.CreateAsyncScope())
        {
            var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await data.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Hotel.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Expired synthetic"), platform.Id);
        }
        using (var denied = await IsolatedSaasHost.PostAsync(owner, RefundDetail(a.First), "/Admin/ReservationManagement/RefundPayment", RefundHttpForm(a, "room", "40,00"))) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0, provider.Calls); Assert.Equal(before, await RefundHttpDigest(host));
    }

    private sealed record RefundHotel(Hotel Hotel, int First, int Second, int Unrelated, int Payment, int OtherPayment, int UnrelatedPayment);
    private static string RefundDetail(int id) => $"/Admin/ReservationManagement/Detail/{id}";
    private static Task<IsolatedSaasHost> RefundHost(RefundHttpProvider provider) => IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true,
        configureServices: services => { services.RemoveAll<IPaymentServiceFactory>(); services.AddSingleton<IPaymentServiceFactory>(provider); });
    private static Dictionary<string, string> RefundHttpForm(RefundHotel a, string scope, string amount) => new() {
        ["ReservationId"] = a.First.ToString(), ["PaymentId"] = a.Payment.ToString(), ["Scope"] = scope, ["AmountText"] = amount,
        ["Type"] = "Refund", ["Reason"] = "OTHER", ["Description"] = "<script>refund</script>" };
    private static string RefundHtmlForm(string html, int payment) => Assert.Single(Regex.Matches(html, "<form\\b[^>]*class=\"refund-form[^\"]*\"[^>]*>.*?</form>", RegexOptions.Singleline)
        .Select(m => m.Value).Where(s => s.Contains($"name=\"PaymentId\" value=\"{payment}\"")));
    private static async Task<RefundHotel> RefundHotelAsync(IsolatedSaasHost host, string slug)
    {
        var hotel = await HotelAsync(host, slug); await using var data = host.Services.CreateAsyncScope();
        await data.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id); var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = new Room { Name = "Refund second <script>refund</script>", RoomCode = "202", Capacity = 2, BasePrice = 1000, IsActive = true }; db.Rooms.Add(room); await db.SaveChangesAsync();
        Reservation Row(int roomId, string group) => new() { RoomId = roomId, ExternalId = group, GuestName = "Synthetic refund", GuestCount = 2,
            CheckInDate = Day, CheckOutDate = Day.AddDays(2), Status = ReservationStatus.Confirmed, TotalPrice = 1000, PaymentMethod = PaymentMethods.CreditCard };
        var a = Row(hotel.Room, "GRP-D81-SAME-KEY"); var b = Row(room.Id, "GRP-D81-SAME-KEY"); var unrelated = Row(room.Id, "GRP-D81-UNRELATED");
        db.Reservations.AddRange(a, b, unrelated); await db.SaveChangesAsync();
        Payment Card(int id, decimal amount, string suffix) => new() { ReservationId = id, Amount = amount, Provider = "Iyzico", Status = "Success",
            Currency = "TRY", ExchangeRateToTry = 1, ConversationId = slug + suffix, ProviderTransactionId = slug + suffix };
        var main = Card(a.Id, 300, "-main"); var other = Card(a.Id, 50, "-other"); var third = Card(unrelated.Id, 30, "-unrelated");
        db.Payments.AddRange(main, other, third); await db.SaveChangesAsync();
        PaymentLedger.Record(db, a, 100, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", main.Id);
        PaymentLedger.Record(db, b, 200, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", main.Id);
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", other.Id);
        PaymentLedger.Record(db, a, 50, PaymentEntryKind.Collection, PaymentMethods.Cash, "test");
        PaymentLedger.Record(db, unrelated, 30, PaymentEntryKind.Collection, PaymentMethods.CreditCard, "test", third.Id);
        await db.SaveChangesAsync(); return new(hotel, a.Id, b.Id, unrelated.Id, main.Id, other.Id, third.Id);
    }
    private static async Task<string> RefundHttpDigest(IsolatedSaasHost host)
    {
        await using var data = host.Services.CreateAsyncScope(); var db = data.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var value = new { Reservations = await db.Reservations.IgnoreQueryFilters().OrderBy(r => r.Id).Select(r => new { r.Id, r.TenantId, r.PaidAmount, r.Status, r.UpdatedAt }).ToListAsync(),
            Payments = await db.Payments.IgnoreQueryFilters().OrderBy(p => p.Id).Select(p => new { p.Id, p.TenantId, p.Status, p.RefundedAmount, p.RefundStatus }).ToListAsync(),
            Entries = await db.PaymentEntries.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => new { e.Id, e.PaymentId, e.ReservationId, e.Amount }).ToListAsync(),
            Refunds = await db.PaymentRefunds.IgnoreQueryFilters().OrderBy(r => r.Id).Select(r => new { r.Id, r.Status, r.Amount, r.ResolvedAt }).ToListAsync() };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    }
    private sealed class RefundHttpProvider : IPaymentServiceFactory, IPaymentService
    {
        public int Calls, Cancels; public bool Throw; public PaymentRefundRequestDto? Last;
        public string ProviderName => "Iyzico"; public IPaymentService GetActiveProvider() => this;
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request) => throw new NotSupportedException();
        public Task<PaymentResultDto> VerifyAsync(string token) => throw new NotSupportedException();
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request)
        {
            Calls++; Last = request; if (Throw) throw new HttpRequestException("Synthetic uncertain provider response");
            return Task.FromResult(new PaymentRefundResultDto { Success = true, Amount = request.Amount, Currency = request.Currency });
        }
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) { Cancels++; return RefundAsync(request); }
    }
}
