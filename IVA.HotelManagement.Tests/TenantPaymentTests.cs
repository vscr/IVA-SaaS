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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantPaymentTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private const string Token = "private-checkout-token";
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? id = null) => new(options, new Context(id ?? A));
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
    // 'notifications' is retained for call-site compatibility; confirmations now go through the outbox.
    private static PaymentManagementService Service(ApplicationDbContext db, Provider provider, Notifications notifications) =>
        new(db, provider, NullLogger<PaymentManagementService>.Instance,
            new TenantAvailabilityCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId))),
            new NotificationOutboxService(db));

    private static async Task<Payment> Seed(ApplicationDbContext db, string cid = "attempt-a", string token = Token)
    {
        var room = new Room { Name = "Test", RoomCode = Guid.NewGuid().ToString("N")[..10] };
        var reservation = new Reservation { Room = room, GuestName = "Test", GuestCount = 1, TotalPrice = 100,
            CheckInDate = DateTime.Today.AddDays(2), CheckOutDate = DateTime.Today.AddDays(3) };
        var payment = new Payment { Reservation = reservation, Provider = "Iyzico", ConversationId = cid,
            Amount = 100, CheckoutTokenHash = PaymentVerification.HashToken(token) };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment;
    }

    [Fact]
    public async Task ForeignTenantAndSwappedTokensNeverReachProvider()
    {
        var options = Memory();
        await using var a = Db(options);
        var paymentA = await Seed(a);
        await using var b = Db(options, B);
        // Even a matching conversation id in a different hotel cannot use A's token.
        var paymentB = await Seed(b, paymentA.ConversationId, "token-b");
        var provider = new Provider();
        var notifications = new Notifications();
        Assert.Equal(0, (await Service(b, provider, notifications).CompletePaymentAsync(Token, paymentA.ConversationId)).ReservationId);
        Assert.Equal(0, (await Service(a, provider, notifications).CompletePaymentAsync("token-b", paymentA.ConversationId)).ReservationId);
        Assert.Equal(0, provider.Calls);
        Assert.Equal("Pending", paymentA.Status);
        Assert.Equal("Pending", paymentB.Status);
        await using var unresolved = new ApplicationDbContext(options);
        Assert.Equal(0, (await Service(unresolved, provider, notifications).CompletePaymentAsync(Token, paymentA.ConversationId)).ReservationId);
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("token")]
    [InlineData("basket")]
    [InlineData("currency")]
    [InlineData("amount")]
    [InlineData("underpaid")]
    [InlineData("transaction")]
    [InlineData("failure")]
    public async Task UntrustedOrMismatchedResultsNeverChangeBalances(string field)
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        var provider = new Provider();
        switch (field)
        {
            case "signature": provider.Result.SignatureVerified = false; break;
            case "token": provider.Result.Token = "foreign"; break;
            case "basket": provider.Result.BasketId = "foreign"; break;
            case "currency": provider.Result.Currency = "EUR"; break;
            case "amount": provider.Result.BasketAmount = 99; break;
            case "underpaid": provider.Result.PaidAmount = 99; break;
            case "transaction": provider.Result.ProviderTransactionId = null; break;
            case "failure": provider.Result.Success = false; break;
        }
        Assert.False((await Service(db, provider, new()).CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal("Pending", payment.Status);
        Assert.Equal(0, payment.Reservation.PaidAmount);
    }

    [Fact]
    public async Task ReplaysReturnSuccessWithoutAnotherCreditOrNotification()
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        var provider = new Provider();
        provider.Result.PaidAmount = 110; // Financing fees are not extra hotel revenue.
        var notifications = new Notifications();
        var service = Service(db, provider, notifications);
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(100, payment.Reservation.PaidAmount);
        Assert.Equal(1, provider.Calls);
        Assert.Equal(1, await db.NotificationOutbox.CountAsync());
        Assert.Null(payment.RawResponse);
    }

    [Fact]
    public async Task LegacyMissingBindingChangedProviderAndCancellationFailClosed()
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        var provider = new Provider();
        var service = Service(db, provider, new());
        payment.CheckoutTokenHash = null;
        await db.SaveChangesAsync();
        Assert.False((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        payment.CheckoutTokenHash = PaymentVerification.HashToken(Token);
        payment.Provider = "Other";
        await db.SaveChangesAsync();
        Assert.False((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(0, provider.Calls);
        payment.Provider = "Iyzico";
        payment.Reservation.Status = ReservationStatus.Cancelled;
        await db.SaveChangesAsync();
        Assert.False((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(ReservationStatus.Cancelled, payment.Reservation.Status);
        Assert.Equal(0, payment.Reservation.PaidAmount);
        Assert.Equal("ReviewRequired", (await db.Payments.SingleAsync()).Status);
    }

    [Fact]
    public async Task TransientProviderFailureCanBeRetried()
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        var provider = new Provider { Throw = true };
        var service = Service(db, provider, new());
        Assert.False((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal("Pending", payment.Status);
        provider.Throw = false;
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
    }

    [Fact]
    public async Task GroupSettlementUsesOutstandingBalancesAndOnlyPendingMembers()
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        payment.Reservation.ExternalId = "GRP-test";
        payment.Reservation.TotalPrice = 70;
        payment.Reservation.PaidAmount = 20;
        var second = new Reservation { Room = payment.Reservation.Room, GuestName = "Second", ExternalId = "GRP-test", TotalPrice = 50 };
        var cancelled = new Reservation { Room = payment.Reservation.Room, GuestName = "Cancelled", ExternalId = "GRP-test", TotalPrice = 200, Status = ReservationStatus.Cancelled };
        db.Reservations.AddRange(second, cancelled);
        await db.SaveChangesAsync();
        var notifications = new Notifications();
        Assert.True((await Service(db, new(), notifications).CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(70, payment.Reservation.PaidAmount);
        Assert.Equal(50, second.PaidAmount);
        Assert.Equal(0, cancelled.PaidAmount);
        Assert.Equal(ReservationStatus.Cancelled, cancelled.Status);
        Assert.Equal(1, await db.NotificationOutbox.CountAsync());
    }

    [Fact]
    public async Task InitializationPersistsDigestAndUniqueBasketCorrelation()
    {
        await using var db = Db(Memory());
        var old = await Seed(db);
        var provider = new Provider();
        Assert.True((await Service(db, provider, new()).StartPaymentAsync(old.ReservationId, "https://hotel.example", "127.0.0.1", "//evil.example")).Success);
        var added = await db.Payments.SingleAsync(p => p.Id != old.Id);
        Assert.Equal(32, added.ConversationId.Length);
        Assert.True(PaymentVerification.MatchesToken(added.CheckoutTokenHash, Token));
        Assert.EndsWith("&lang=tr", provider.Initialized!.CallbackUrl);
        Assert.Equal(added.ConversationId, provider.Initialized.ConversationId);
    }

    [Fact]
    public async Task CallbackControllerRejectsForeignTokensAndKeepsRedirectLocal()
    {
        await using var db = Db(Memory());
        var payment = await Seed(db);
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        var controller = new IVA.HotelManagement.Web.Controllers.PaymentController(Service(db, new(), new()), null!)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http },
            TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(http, new TempDataProvider())
        };
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(await controller.PaymentCallback("foreign", payment.ConversationId));
        var redirect = Assert.IsType<Microsoft.AspNetCore.Mvc.RedirectResult>(await controller.PaymentCallback(Token, payment.ConversationId, "/evil.example"));
        // The return link carries the guest token (assigned on SaveChanges) so the anonymous payer can open the confirmation.
        var token = payment.Reservation.GuestAccessToken;
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal($"/tr/Reservation/Confirmation/{payment.ReservationId}?t={token}", redirect.Url);
        Assert.DoesNotContain("evil", redirect.Url);
    }

    private sealed class TempDataProvider : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(Microsoft.AspNetCore.Http.HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(Microsoft.AspNetCore.Http.HttpContext context, IDictionary<string, object> values) { }
    }

    [Fact]
    public void SignatureUsesOfficialVectorAndRejectsTamperingMissingSignaturesAndFraudReview()
    {
        Assert.True(PaymentVerification.VerifySignature("836c3a6c8db86c81043f2ca74edb13518b54a813f454f8dd762f0dd658610173",
            "sandbox-qaIiLIxhjMgx3LSKIVvp6j17NunHOFtD", "22416032", "TRY", "basketId", "conversationId", "10.5", "10.5"));
        var response = new Iyzipay.Model.CheckoutForm { Status = "success", PaymentStatus = "SUCCESS", Token = Token,
            PaymentId = "txn", Currency = "TRY", BasketId = "attempt-a", ConversationId = null, PaidPrice = "100.00", Price = "100.0", FraudStatus = 1 };
        response.Signature = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("test-secret"),
            Encoding.UTF8.GetBytes($"SUCCESS:txn:TRY:attempt-a::100:100:{Token}")));
        Assert.True(PaymentVerification.ReadCheckout(response, Token, "test-secret").Success);
        Assert.False(PaymentVerification.ReadCheckout(response, "other-token", "test-secret").Success);
        Assert.False(PaymentVerification.ReadCheckout(response, Token, "other-hotel-secret").Success);
        response.FraudStatus = 0;
        Assert.False(PaymentVerification.ReadCheckout(response, Token, "test-secret").Success);
        response.FraudStatus = 1;
        response.Price = "99";
        Assert.False(PaymentVerification.ReadCheckout(response, Token, "test-secret").Success);
        response.Signature = null;
        Assert.False(PaymentVerification.ReadCheckout(response, Token, "test-secret").Success);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SqlConcurrentCallbacksCommitExactlyOneCreditAndNotification()
    {
        await ConcurrentScenario(false);
        await ConcurrentScenario(true);
    }

    private static async Task ConcurrentScenario(bool separateAttempts)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(
            $"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var setup = Db(options);
        try
        {
            await setup.Database.MigrateAsync();
            // InitialPg creates no catalog rows; tenant-owned writes below FK to Tenant, so create it.
            setup.Tenants.Add(new Tenant { Id = A, Slug = "legacy-hotel", Name = "Test Hotel", IsActive = true });
            await setup.SaveChangesAsync();
            var payment = await Seed(setup);
            var secondCid = payment.ConversationId;
            if (separateAttempts)
            {
                secondCid = "attempt-b";
                setup.Payments.Add(new Payment { ReservationId = payment.ReservationId, Provider = "Iyzico",
                    ConversationId = secondCid, CheckoutTokenHash = PaymentVerification.HashToken(Token), Amount = 100 });
                await setup.SaveChangesAsync();
            }
            var barrier = new SaveBarrier();
            var concurrentOptions = new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(barrier).Options;
            await using var first = Db(concurrentOptions);
            await using var second = Db(concurrentOptions);
            var notifications = new Notifications();
            var secondProvider = new Provider();
            secondProvider.Result.BasketId = secondCid;
            if (separateAttempts) secondProvider.Result.ProviderTransactionId = "txn-b";
            var results = await Task.WhenAll(
                Service(first, new(), notifications).CompletePaymentAsync(Token, payment.ConversationId),
                Service(second, secondProvider, notifications).CompletePaymentAsync(Token, secondCid));
            if (separateAttempts) Assert.Single(results.Where(r => r.Success));
            else Assert.All(results, r => Assert.True(r.Success));
            await using var verify = Db(options);
            Assert.Equal(100, (await verify.Reservations.SingleAsync()).PaidAmount);
            Assert.Equal(1, await verify.Payments.CountAsync(p => p.Status == "Success"));
            Assert.Equal(1, await verify.NotificationOutbox.CountAsync());
            Assert.Equal(separateAttempts ? 3 : 2, barrier.Arrivals);
            if (separateAttempts) Assert.Equal(1, await verify.Payments.CountAsync(p => p.Status == "ReviewRequired"));
            // The SQL index, not just the service precheck, prevents reuse of a provider payment.
            var winner = await verify.Payments.SingleAsync(p => p.Status == "Success");
            verify.Payments.Add(new Payment { ReservationId = payment.ReservationId, Provider = winner.Provider,
                ConversationId = "duplicate-provider", ProviderTransactionId = winner.ProviderTransactionId, Amount = 100 });
            await Assert.ThrowsAsync<DbUpdateException>(() => verify.SaveChangesAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private sealed class SaveBarrier : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Arrivals;
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref Arrivals) == 2) gate.TrySetResult();
            await gate.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }
    }
    [Fact]
    public async Task UnconfiguredProviderStartsNoPaymentAndHidesTheTechnicalReason()
    {
        var options = Memory();
        await using var db = Db(options);
        var payment = await Seed(db);
        var before = await db.Payments.CountAsync();
        var result = await Service(db, new Provider { IsConfigured = false }, new Notifications())
            .StartPaymentAsync(payment.ReservationId, "https://hotel.example", "127.0.0.1", "tr");
        Assert.False(result.Success);
        Assert.Equal("Online ödeme şu anda kullanılamıyor. Lütfen otelle iletişime geçin.", result.ErrorMessage);
        Assert.Equal(before, await db.Payments.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChannexCheckoutIsPublishedOnlyIfTheReservationStillMatchesItsQuote(bool changeDuringInitialization)
    {
        var options = Memory();
        await using var db = Db(options);
        var reservation = new Reservation
        {
            Room = new Room { RoomCode = "101", Name = "OTA room", Capacity = 2 },
            GuestName = "Test guest", ExternalId = "channex:property:booking:0", Currency = "TRY",
            CheckInDate = new(2027, 2, 11), CheckOutDate = new(2027, 2, 13),
            Status = ReservationStatus.Confirmed, TotalPrice = 6000m
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        var provider = new Provider();
        if (changeDuringInitialization)
        {
            provider.DuringInitialization = async () =>
            {
                await using var update = Db(options);
                (await update.Reservations.SingleAsync()).TotalPrice = 5500m;
                await update.SaveChangesAsync();
            };
        }

        var result = await Service(db, provider, new Notifications())
            .StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr");
        Assert.Equal(6000m, provider.Initialized!.Amount);
        Assert.Equal(!changeDuringInitialization, result.Success);
        if (changeDuringInitialization)
        {
            Assert.Null(result.Token);
            Assert.Empty(await db.Payments.ToListAsync());
        }
        else
        {
            Assert.Equal(6000m, (await db.Payments.SingleAsync()).Amount);
        }
    }

    [Theory]
    [InlineData(false, "key", "secret", "https://sandbox.example", false)]
    [InlineData(true, "", "secret", "https://sandbox.example", false)]
    [InlineData(true, "CHANGE_ME", "secret", "https://sandbox.example", false)]
    [InlineData(true, "key", "secret", "", false)]
    [InlineData(true, "key", "secret", "https://sandbox.example", true)]
    public void IyzicoIsConfiguredOnlyWhenEnabledWithCredentials(bool enabled, string key, string secret, string url, bool expected)
    {
        var provider = new IyzicoPaymentService(Microsoft.Extensions.Options.Options.Create(
            new IVA.HotelManagement.Core.Models.IyzicoSettings { IsEnabled = enabled, ApiKey = key, SecretKey = secret, BaseUrl = url }));
        Assert.Equal(expected, provider.IsConfigured);
    }

    private sealed class Provider : IPaymentService, IPaymentServiceFactory
    {
        public bool IsConfigured { get; init; } = true;
        public int Calls;
        public bool Throw;
        public PaymentRequestDto? Initialized;
        public Func<Task>? DuringInitialization;
        public PaymentResultDto Result = new() { Success = true, SignatureVerified = true, Token = Token,
            BasketId = "attempt-a", Currency = "TRY", BasketAmount = 100, PaidAmount = 100, ProviderTransactionId = "txn" };
        public string ProviderName => "Iyzico";
        public IPaymentService GetActiveProvider() => this;
        public async Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request)
        {
            Initialized = request;
            if (DuringInitialization != null) await DuringInitialization();
            return new PaymentInitResultDto { Success = true, Token = Token };
        }
        public Task<PaymentResultDto> VerifyAsync(string token)
        {
            Calls++;
            if (Throw) throw new HttpRequestException("fake provider unavailable");
            return Task.FromResult(Result);
        }
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
    }
    private sealed class Notifications : IReservationNotificationService
    {
        public int Count;
        public Task NotifyNewReservationAsync(int id, string? guestLang = null, bool isUpdate = false) { Interlocked.Increment(ref Count); return Task.CompletedTask; }
        public Task NotifyGroupReservationAsync(List<int> ids, string? guestLang = null, bool isUpdate = false) { Interlocked.Increment(ref Count); return Task.CompletedTask; }
        public Task NotifyStatusChangedAsync(int id, string oldStatus, string newStatus, string? guestLang = null) => Task.CompletedTask;
        public Task SendCheckInRemindersAsync() => Task.CompletedTask;
        public Task NotifyICalReservationAsync(int id, string source, bool isCancelled) => Task.CompletedTask;
        public Task NotifyBookingBlockedDateAsync(string code, string name, DateTime start, DateTime end, string url) => Task.CompletedTask;
        public Task NotifyAgencyCancellationAsync(int reservationId) => Task.CompletedTask;
        public Task SendAgencyReservationNotificationAsync(string email, string agency, string room, DateTime start, DateTime end, string guest, int count, bool breakfast, int id, bool autoConfirmed = false) => Task.CompletedTask;
    }
}
