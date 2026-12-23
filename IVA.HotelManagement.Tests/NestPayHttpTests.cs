extern alias WebHost;
using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.NestPay;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using NestStore = WebHost::IVA.HotelManagement.Web.Services.TenantIntegrationStore;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static Action<IServiceCollection> NestPayServices(INestPayStatusQuery? query = null) => services =>
    {
        services.RemoveAll<NestPayBankCatalog>(); services.AddSingleton(NestPayTests.Catalog());
        services.RemoveAll<INestPayStatusQuery>();
        services.AddSingleton(query ?? (INestPayStatusQuery)new NestPayStatusQueryUnavailable());
    };

    private static async Task NestPaySetup(IsolatedSaasHost host, Hotel hotel, NestPaySettings? settings = null)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.SiteSettings.Add(new SiteSetting { Key = PaymentProviders.SettingKey, Value = PaymentProviders.NestPay });
        await scope.ServiceProvider.GetRequiredService<NestStore>().SaveAsync("NestPay", settings ?? NestPayTests.Settings());
    }
    private static async Task<(int Id, string Token)> NestPayBooking(IsolatedSaasHost host, Hotel hotel, string name = "IVA POS test")
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var booking = new Reservation { RoomId = hotel.Room, GuestName = name, GuestEmail = "pos-test@example.test",
            GuestCount = 1, Currency = "TL", TotalPrice = 95.93m, CheckInDate = Day, CheckOutDate = Day.AddDays(1) };
        db.Reservations.Add(booking); await db.SaveChangesAsync();
        return (booking.Id, booking.GuestAccessToken!);
    }
    private static async Task<(Payment Payment, decimal Paid, int Entries, int Outbox)> NestPaySnapshot(IsolatedSaasHost host, Hotel hotel, string cid)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.ConversationId == cid);
        var paid = await db.Reservations.Where(r => r.Id == payment.ReservationId).Select(r => r.PaidAmount).SingleAsync();
        return (payment, paid, await db.PaymentEntries.CountAsync(e => e.PaymentId == payment.Id), await db.NotificationOutbox.CountAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task NestPayCallbacksBindHostTokenSignatureAndOrderAndCreditOnce()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: NestPayServices());
        var a = await HotelAsync(host, "np-callback-a"); var b = await HotelAsync(host, "np-callback-b");
        foreach (var hotel in new[] { a, b })
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
            var merchant = NestPayTests.Settings(hotel == a ? "SYNTH001" : "SYNTH002");
            if (hotel == b) merchant.StoreKey = "synthetic-other-tenant-key";
            await NestPaySetup(host, hotel, merchant);
        }
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        async Task<(string Cid, string Callback)> Start(bool render = true)
        {
            var booking = await NestPayBooking(host, a);
            if (!render)
            {
                await using var scope = host.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
                var started = await scope.ServiceProvider.GetRequiredService<IPaymentManagementService>().StartPaymentAsync(
                    booking.Id, $"http://{a.Host}:{host.Port}", "127.0.0.1", "tr");
                Assert.True(started.Success);
                return (started.RedirectFields!["oid"]!, new Uri(started.RedirectFields["okUrl"]!).PathAndQuery);
            }
            var path = $"/Payment/Checkout/{booking.Id}?t={Uri.EscapeDataString(booking.Token)}";
            Assert.Equal(HttpStatusCode.NotFound, (await cb.GetAsync(path)).StatusCode);
            using var checkout = await IsolatedSaasHost.PostAsync(ca, path, path, new());
            Assert.Equal(HttpStatusCode.OK, checkout.StatusCode);
            var html = WebUtility.HtmlDecode(await checkout.Content.ReadAsStringAsync());
            Assert.Contains("data-payment-redirect", html);
            Assert.Contains("mobile-no-zoom.css", html);
            Assert.Contains("payment-redirect.js", html);
            Assert.DoesNotContain(NestPayTests.Settings().StoreKey, html);
            Assert.DoesNotContain("name=\"pan\"", html);
            var cid = IsolatedSaasHost.Input(html, "oid");
            var url = IsolatedSaasHost.Input(html, "okUrl");
            return (cid, new Uri(url).PathAndQuery);
        }
        async Task<HttpResponseMessage> Send(HttpClient client, string callback, Dictionary<string, string?> fields) =>
            await client.PostAsync(callback, new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value ?? ""))));

        var first = await Start();
        var good = NestPayTests.Callback(first.Cid);
        var bad = new Dictionary<string, string?>(good) { ["amount"] = "0.01" };
        using (var response = await Send(ca, first.Callback, bad)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await Send(cb, first.Callback, good)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await Send(ca, first.Callback.Replace("cbt=", "cbt=wrong"), good)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var pending = await NestPaySnapshot(host, a, first.Cid);
        Assert.Equal("Pending", pending.Payment.Status); Assert.Null(pending.Payment.RawResponse);
        Assert.Equal(0, pending.Paid); Assert.Equal(0, pending.Entries);
        // Form multivalues are ambiguous; even a copied hash cannot authorize them.
        using (var response = await ca.PostAsync(first.Callback, new FormUrlEncodedContent(
            good.Select(f => new KeyValuePair<string, string>(f.Key, f.Value ?? "")).Append(new("oid", "other")))))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var pair = await Task.WhenAll(Send(ca, first.Callback, good), Send(ca, first.Callback, good));
        foreach (var response in pair)
        {
            using (response) { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("?t=", response.Headers.Location!.OriginalString); }
        }
        var settled = await NestPaySnapshot(host, a, first.Cid);
        Assert.Equal("Success", settled.Payment.Status); Assert.Equal(95.93m, settled.Paid); Assert.Equal(1, settled.Entries);
        Assert.DoesNotContain("sensitive", settled.Payment.RawResponse);
        using (var response = await Send(ca, first.Callback, bad)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await Send(ca, first.Callback, good)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var replay = await NestPaySnapshot(host, a, first.Cid);
        Assert.Equal(settled.Payment.Status, replay.Payment.Status);
        Assert.Equal(settled.Paid, replay.Paid); Assert.Equal(settled.Entries, replay.Entries); Assert.Equal(settled.Outbox, replay.Outbox);

        var second = await Start(render: false);
        var duplicate = NestPayTests.Callback(second.Cid); // already credited tx-1
        using (var response = await Send(ca, second.Callback, duplicate)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var rejected = await NestPaySnapshot(host, a, second.Cid);
        Assert.Equal("Pending", rejected.Payment.Status); Assert.Equal(0, rejected.Paid); Assert.Equal(0, rejected.Entries);
        // Same return address serves failUrl: a signed decline never credits the reservation.
        var declined = NestPayTests.Callback(second.Cid, "tx-declined");
        declined["Response"] = "Declined"; declined["ProcReturnCode"] = "05"; NestPayTests.Sign(declined);
        using (var response = await Send(ca, second.Callback, declined)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var failed = await NestPaySnapshot(host, a, second.Cid);
        Assert.Equal("Pending", failed.Payment.Status); Assert.Equal(0, failed.Paid); Assert.Equal(0, failed.Entries);
        Assert.Null(failed.Payment.RawResponse); Assert.Null(failed.Payment.ProviderTransactionId);
        Assert.Equal(rejected.Outbox, failed.Outbox);
        // Known hash but wrong merchant cannot approve.
        var third = await Start(render: false);
        var otherSettings = NestPayTests.Settings("SYNTH002"); otherSettings.StoreKey = "synthetic-other-tenant-key";
        var foreign = NestPayTests.Callback(third.Cid, "foreign", otherSettings);
        using (var response = await Send(ca, third.Callback, foreign)) Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, (await NestPaySnapshot(host, a, third.Cid)).Paid);
        // A legitimately signed response for another order cannot reserve that order's bank transaction.
        var fourth = await Start(render: false);
        var forThird = NestPayTests.Callback(third.Cid, "tx-third");
        using (var response = await Send(ca, fourth.Callback, forThird)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var wrongOrder = await NestPaySnapshot(host, a, fourth.Cid);
        Assert.Equal("ReviewRequired", wrongOrder.Payment.Status);
        Assert.Null(wrongOrder.Payment.ProviderTransactionId); Assert.Equal(0, wrongOrder.Paid);
        using (var response = await Send(ca, third.Callback, forThird)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("Success", (await NestPaySnapshot(host, a, third.Cid)).Payment.Status);

    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task NestPayPlatformCredentialsAreEncryptedMaskedAuditedAndIsolated()
    {
        var email = new CapturingEmail();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        { NestPayServices()(services); services.AddSingleton<IEmailService>(email); });
        var a = await HotelAsync(host, "np-platform-a"); var b = await HotelAsync(host, "np-platform-b");
        foreach (var hotel in new[] { a, b })
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        }
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        var detail = $"/Platform/{a.Id}"; var action = detail + "/PaymentProvider";
        Dictionary<string, string> Form(string bank = "isbank", string merchant = "SYNTH001", string key = @"synthetic\|store-key") =>
            new() { ["provider"] = "nestpay", ["bank"] = bank, ["storeNo"] = merchant, ["storeKey"] = key,
                ["environment"] = "sandbox", ["enabled"] = "true" };
        using (var badBank = await IsolatedSaasHost.PostAsync(platform, detail, action, Form("https://attacker.example.test")))
            Assert.Contains("Yapılandırılmış listeden", WebUtility.HtmlDecode(await badBank.Content.ReadAsStringAsync()));
        using (await IsolatedSaasHost.PostAsync(platform, detail, action, Form())) { }
        var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, detail));
        Assert.Contains("sonu H001", page);
        Assert.DoesNotContain("SYNTH001", page); Assert.DoesNotContain(NestPayTests.Settings().StoreKey, page);
        Assert.Contains("Test ödemesi yap", page);
        Assert.Contains(email.Sent, m => m.To == a.Email && m.Subject == "Ödeme ayarları değiştirildi");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal("NestPay", scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PaymentSettings>>().Value.ActiveProvider);
            var row = await db.TenantIntegrationCredentials.SingleAsync(c => c.Section == "NestPay");
            Assert.DoesNotContain("SYNTH001", row.ProtectedPayload); Assert.DoesNotContain("store-key", row.ProtectedPayload);
            Assert.Equal("nestpay-test", (await db.PaymentCredentialAudits.SingleAsync()).Environment);
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var ownerPage = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/PaymentMethods"));
        Assert.Contains("NestPay · İş Bankası", ownerPage); Assert.DoesNotContain("name=\"storeKey\"", ownerPage);
        Assert.DoesNotContain("SYNTH001", ownerPage);
        using var other = host.Client(b.Host);
        Assert.DoesNotContain("value=\"CreditCard\"", await IsolatedSaasHost.PageAsync(other, "/Reservation/Create"));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(detail)).StatusCode);
        var booking = await NestPayBooking(host, a); var foreign = await NestPayBooking(host, b);
        using (var wrong = await IsolatedSaasHost.PostAsync(platform, detail + "/PaymentTest", detail + "/PaymentTest",
            new() { ["reservationId"] = foreign.Id.ToString() })) Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        using (var own = await IsolatedSaasHost.PostAsync(platform, detail + "/PaymentTest", detail + "/PaymentTest",
            new() { ["reservationId"] = booking.Id.ToString() }))
        { Assert.Equal(HttpStatusCode.Redirect, own.StatusCode); Assert.Contains("/Payment/Checkout/" + booking.Id, own.Headers.Location!.OriginalString); }
        const string methods = "/Admin/PaymentMethods";
        using (await IsolatedSaasHost.PostAsync(owner, methods, methods + "/UpdateCardPayment",
            new() { ["enabled"] = "false", ["currentPassword"] = IsolatedSaasHost.Password, ["returnTab"] = "odeme" })) { }
        Assert.Contains("Duraklatıldı", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, methods)));
        using (await IsolatedSaasHost.PostAsync(owner, methods, methods + "/UpdateCardPayment",
            new() { ["enabled"] = "true", ["currentPassword"] = IsolatedSaasHost.Password, ["returnTab"] = "odeme" })) { }
        foreach (var role in new[] { TenantRole.Administrator, TenantRole.Staff })
        {
            await MembershipAndLoginAsync(host, a, owner, role);
            using var roleResponse = await owner.GetAsync(methods);
            if (role == TenantRole.Staff)
            {
                Assert.Equal(HttpStatusCode.Redirect, roleResponse.StatusCode);
                Assert.Contains("AccessDenied", roleResponse.Headers.Location!.OriginalString);
                continue;
            }
            Assert.Equal(HttpStatusCode.OK, roleResponse.StatusCode);
            var rolePage = WebUtility.HtmlDecode(await roleResponse.Content.ReadAsStringAsync());
            Assert.Contains("NestPay · İş Bankası", rolePage);
            Assert.DoesNotContain("name=\"storeKey\"", rolePage);
            Assert.DoesNotContain("SYNTH001", rolePage);
        }
        // Change bank account: the old account survives encrypted in the tenant archive.
        using (await IsolatedSaasHost.PostAsync(platform, detail, action, Form(merchant: "SYNTH003", key: "synthetic-new-key"))) { }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var factory = scope.ServiceProvider.GetRequiredService<IPaymentServiceFactory>();
            var old = factory.GetProviderFor(NestPayPaymentService.AccountRefFor(NestPayTests.Settings()));
            Assert.Equal(NestPayPaymentService.AccountRefFor(NestPayTests.Settings()), old.AccountRef);
            Assert.True((await old.VerifyCallbackAsync(NestPayTests.Callback(), new Payment { ConversationId = "order-1", Amount = 95.93m, Currency = "TRY" })).Success);
        }
    }
    private sealed class NestPayQueryProbe : INestPayStatusQuery
    {
        public bool Approved { get; set; }
        public List<string> Orders { get; } = [];
        public Task<PaymentResultDto> QueryAsync(NestPaySettings settings, Uri api, string orderId)
        {
            Orders.Add(orderId);
            return Task.FromResult(new PaymentResultDto
            {
                Success = Approved, SignatureVerified = Approved, ConversationId = orderId, BasketId = orderId,
                Currency = "TRY", BasketAmount = 95.93m, PaidAmount = 95.93m, ProviderTransactionId = "np-review-tx"
            });
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task NestPayVerifiedReviewCanBeRequeriedWithoutAnotherChargeOrCredit()
    {
        var query = new NestPayQueryProbe();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: NestPayServices(query));
        var a = await HotelAsync(host, "np-review");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        var settings = NestPayTests.Settings(); settings.ApiUser = "synthetic-api"; settings.ApiPassword = "synthetic-api-password";
        await NestPaySetup(host, a, settings);
        var booking = await NestPayBooking(host, a);
        PaymentInitResultDto started;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            started = await scope.ServiceProvider.GetRequiredService<IPaymentManagementService>().StartPaymentAsync(
                booking.Id, $"http://{a.Host}:{host.Port}", "127.0.0.1", "tr");
        }
        Assert.True(started.Success);
        var cid = started.RedirectFields!["oid"]!;
        using var guest = host.Client(a.Host);
        var fields = NestPayTests.Callback(cid, "np-review-tx");
        using (var callback = await guest.PostAsync(new Uri(started.RedirectFields["okUrl"]!).PathAndQuery,
            new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value ?? "")))))
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var review = await NestPaySnapshot(host, a, cid);
        Assert.Equal("ReviewRequired", review.Payment.Status); Assert.Equal(0, review.Paid); Assert.Equal(0, review.Entries);
        Assert.Single(query.Orders);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        query.Approved = true;
        var detail = "/Admin/ReservationManagement/Detail/" + booking.Id;
        var form = new Dictionary<string, string> { ["paymentId"] = review.Payment.Id.ToString(), ["reservationId"] = booking.Id.ToString() };
        using (var reconcile = await IsolatedSaasHost.PostAsync(owner, detail, "/Admin/ReservationManagement/ReconcilePayment", form))
            Assert.Equal(HttpStatusCode.Redirect, reconcile.StatusCode);
        var credited = await NestPaySnapshot(host, a, cid);
        Assert.Equal("Success", credited.Payment.Status); Assert.Equal(95.93m, credited.Paid); Assert.Equal(1, credited.Entries);
        Assert.Equal(2, query.Orders.Count);
        using (var replay = await IsolatedSaasHost.PostAsync(owner, detail, "/Admin/ReservationManagement/ReconcilePayment", form))
            Assert.Equal(HttpStatusCode.Redirect, replay.StatusCode);
        Assert.Equal(2, query.Orders.Count);
        Assert.Equal(credited.Entries, (await NestPaySnapshot(host, a, cid)).Entries);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("Declined", "05")]
    [InlineData("Error", "99")]
    [InlineData(null, "00")]
    public async Task NestPayRejectedCallbacksLeaveNoWritesAllowRetryAndReservationExpiry(string? response, string code)
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: NestPayServices());
        var hotel = await HotelAsync(host, "np-rejected");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic", [ModuleKeys.OnlinePayment]);
        await NestPaySetup(host, hotel);
        var booking = await NestPayBooking(host, hotel);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Reservations.SingleAsync(r => r.Id == booking.Id)).PaymentMethod = PaymentMethods.CreditCard;
            await db.SaveChangesAsync();
        }

        using var guest = host.Client(hotel.Host);
        var path = $"/Payment/Checkout/{booking.Id}?t={Uri.EscapeDataString(booking.Token)}";
        async Task<(string Cid, string Callback)> Start()
        {
            using var checkout = await IsolatedSaasHost.PostAsync(guest, path, path, new());
            Assert.Equal(HttpStatusCode.OK, checkout.StatusCode);
            var html = WebUtility.HtmlDecode(await checkout.Content.ReadAsStringAsync());
            Assert.Contains("data-payment-redirect", html);
            return (IsolatedSaasHost.Input(html, "oid"), new Uri(IsolatedSaasHost.Input(html, "okUrl")).PathAndQuery);
        }
        async Task<string> ReservationSnapshot()
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var row = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.AsNoTracking().SingleAsync(r => r.Id == booking.Id);
            return System.Text.Json.JsonSerializer.Serialize(row);
        }

        var first = await Start();
        var before = await NestPaySnapshot(host, hotel, first.Cid);
        var reservationBefore = await ReservationSnapshot();
        var fields = NestPayTests.Callback(first.Cid, "rejected-tx");
        if (response == null) fields.Remove("Response"); else fields["Response"] = response;
        fields["ProcReturnCode"] = code; NestPayTests.Sign(fields);
        using (var callback = await guest.PostAsync(first.Callback,
            new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value ?? "")))))
        {
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
            using var landing = await guest.GetAsync(callback.Headers.Location!);
            // Turkish URLs have a canonical 301 before rendering the token-protected confirmation.
            var confirmation = WebUtility.HtmlDecode(landing.StatusCode == HttpStatusCode.MovedPermanently
                ? await IsolatedSaasHost.PageAsync(guest, landing.Headers.Location!.OriginalString)
                : await landing.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
            Assert.Contains("Ödeme alınamadı. Lütfen tekrar deneyin.", confirmation);
            Assert.Contains("id=\"cardRetryPay\"", confirmation);
        }
        var after = await NestPaySnapshot(host, hotel, first.Cid);
        Assert.Equal("Pending", after.Payment.Status);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before.Payment), System.Text.Json.JsonSerializer.Serialize(after.Payment));
        Assert.Equal(reservationBefore, await ReservationSnapshot());
        Assert.Equal(0, after.Paid); Assert.Equal(0, after.Entries); Assert.Equal(before.Outbox, after.Outbox);

        // The same guest can create a new bank session for the same still-unpaid reservation.
        var second = await Start();
        Assert.NotEqual(first.Cid, second.Cid);
        var retry = await NestPaySnapshot(host, hotel, second.Cid);
        Assert.Equal(booking.Id, retry.Payment.ReservationId); Assert.Equal("Pending", retry.Payment.Status);
        Assert.Equal(0, retry.Paid); Assert.Equal(0, retry.Entries); Assert.Equal(before.Outbox, retry.Outbox);

        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var reservation = await db.Reservations.SingleAsync(r => r.Id == booking.Id);
            var now = DateTime.UtcNow;
            Assert.True(await ReservationExpiryGuard.IsProtectedAsync(db, reservation, now));
            var future = now.AddMinutes(31);
            Assert.False(await ReservationExpiryGuard.IsProtectedAsync(db, reservation, future));
            var job = new ReservationExpiryJob(db, scope.ServiceProvider.GetRequiredService<ISiteSettingService>(),
                scope.ServiceProvider.GetRequiredService<TenantAvailabilityCache>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ReservationExpiryJob>.Instance, new NestPayExpiryClock(future));
            await job.RunAsync(default);
            await db.Entry(reservation).ReloadAsync();
            Assert.Equal(ReservationStatus.Cancelled, reservation.Status);
            Assert.Equal(0, reservation.PaidAmount); Assert.Empty(await db.PaymentEntries.ToListAsync());
            Assert.All(await db.Payments.ToListAsync(), p => Assert.Equal("Pending", p.Status));
        }
    }

    private sealed class NestPayExpiryClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(now, DateTimeKind.Utc));
    }

}
