using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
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

/// <summary>
/// Heritage satış 5b: kartla kapora (PrepaymentDeposit), kesinleşmiş rezervasyonun kalan online ödemesi ve odalara
/// paylaştırma, kart ödemesi durumu (GuestCardPaymentState / CardPaymentStateLoader) ve süre aşımı koruması.
/// </summary>
public sealed class PrepaymentDepositTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
    private const string Token = "deposit-checkout-token";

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
    private static PaymentManagementService Service(ApplicationDbContext db, Provider provider) =>
        new(db, provider, NullLogger<PaymentManagementService>.Instance,
            new TenantAvailabilityCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId))),
            new NotificationOutboxService(db));

    private static async Task<Reservation> SeedReservation(ApplicationDbContext db, decimal total = 300, decimal prepayment = 100,
        string? group = null, Room? room = null)
    {
        var reservation = new Reservation
        {
            Room = room ?? new Room { Name = "Test", RoomCode = Guid.NewGuid().ToString("N")[..10] },
            GuestName = "Test Guest", GuestCount = 1, TotalPrice = total, PrepaymentAmount = prepayment, PrepaymentNights = 1,
            PaymentMethod = PaymentMethods.CreditCard, ExternalId = group,
            CheckInDate = DateTime.Today.AddDays(5), CheckOutDate = DateTime.Today.AddDays(8)
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation;
    }

    /// <summary>Başlatılan ödemeyi sağlayıcının doğrulanmış sonucu olarak tamamlar.</summary>
    private static async Task<(bool Success, Payment Payment)> StartAndComplete(ApplicationDbContext db, Provider provider, int reservationId,
        string mode, string txn)
    {
        var service = Service(db, provider);
        var init = await service.StartPaymentAsync(reservationId, "https://hotel.example", "127.0.0.1", "tr", mode);
        Assert.True(init.Success, init.ErrorMessage);
        var payment = await db.Payments.OrderByDescending(p => p.Id).FirstAsync();
        provider.Result = new PaymentResultDto { Success = true, SignatureVerified = true, Token = Token, BasketId = payment.ConversationId,
            Currency = "TRY", BasketAmount = payment.Amount, PaidAmount = payment.Amount, ProviderTransactionId = txn };
        var result = await service.CompletePaymentAsync(Token, payment.ConversationId);
        return (result.Success, payment);
    }

    [Fact]
    public async Task UsdCheckoutFreezesRateAndCreditsTryLedger()
    {
        await using var db = Db(Memory());
        var booking = await SeedReservation(db, total: 300);
        db.SiteSettings.AddRange(
            new SiteSetting { Key = "payment_online_enabled", Value = "true" },
            new SiteSetting { Key = "exchange_rate_usd", Value = "0.025000" },
            new SiteSetting { Key = "exchange_rate_eur", Value = "0.020000" });
        await db.SaveChangesAsync();
        var provider = new Provider();
        var service = Service(db, provider);

        // B4: döviz bağlantısı da yalnız kalanın tamamı ya da ön ödeme; ara tutar (₺200) reddedilir.
        Assert.False((await service.QuotePaymentAsync(booking.Id, customAmount: 5m, currency: "USD")).Success);
        var quote = await service.QuotePaymentAsync(booking.Id, currency: "USD");
        Assert.True(quote.Success, quote.ErrorMessage);
        Assert.Equal(("USD", 7.5m, 300m), (quote.Currency, quote.ChargeAmount, quote.ChargeAmountTry));
        var eur = await service.QuotePaymentAsync(booking.Id, "deposit", currency: "EUR");
        Assert.Equal(("EUR", 2m, 100m), (eur.Currency, eur.ChargeAmount, eur.ChargeAmountTry));
        Assert.True((await service.StartPaymentAsync(booking.Id, "https://hotel.example", "127.0.0.1", "tr", currency: "USD")).Success);
        var payment = await db.Payments.SingleAsync();
        Assert.Equal(("USD", 7.5m, 40m), (payment.Currency, payment.Amount, payment.ExchangeRateToTry));
        Assert.Equal(("USD", 7.5m), (provider.Initialized!.Currency, provider.Initialized.Amount));

        // Changing the displayed rate after initialization cannot change the booked TRY credit.
        (await db.SiteSettings.SingleAsync(s => s.Key == "exchange_rate_usd")).Value = "0.020000";
        await db.SaveChangesAsync();
        provider.Result = new PaymentResultDto { Success = true, SignatureVerified = true, Token = Token,
            BasketId = payment.ConversationId, Currency = "USD", BasketAmount = 7.5m, PaidAmount = 7.5m,
            ProviderTransactionId = "txn-usd" };
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(300m, booking.PaidAmount);
        Assert.Equal(300m, await db.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => e.Amount));
        Assert.False((await service.QuotePaymentAsync(booking.Id, currency: "USD")).Success);
        Assert.False((await service.QuotePaymentAsync(booking.Id, customAmount: 1m, currency: "GBP")).Success);
    }

    [Fact]
    public async Task FullFxRefundReversesExactTryCreditIncludingRoundingClosure()
    {
        await using var db = Db(Memory());
        var booking = await SeedReservation(db, total: 100.14m);
        db.SiteSettings.AddRange(new SiteSetting { Key = "payment_online_enabled", Value = "true" },
            new SiteSetting { Key = "exchange_rate_usd", Value = "0.030000" });
        await db.SaveChangesAsync();
        var provider = new Provider();
        var service = Service(db, provider);
        var quote = await service.QuotePaymentAsync(booking.Id, currency: "USD");
        Assert.True(quote.Success, quote.ErrorMessage);
        Assert.Equal(3m, quote.ChargeAmount);
        Assert.True((await service.StartPaymentAsync(booking.Id, "https://hotel.example", "127.0.0.1", "tr", currency: "USD")).Success);
        var payment = await db.Payments.SingleAsync();
        provider.Result = new PaymentResultDto { Success = true, SignatureVerified = true, Token = Token,
            BasketId = payment.ConversationId, Currency = "USD", BasketAmount = 3m, PaidAmount = 3m,
            ProviderTransactionId = "txn-usd-full" };
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal(100.14m, booking.PaidAmount);

        provider.RefundResult = request => new PaymentRefundResultDto { Success = true, Amount = request.Amount, Currency = request.Currency };
        var refund = await service.RefundPaymentAsync(new PaymentRefundRequestDto { PaymentId = payment.Id, Amount = 3m, Type = "Refund" });
        Assert.True(refund.Success, refund.ErrorMessage);
        Assert.Equal("USD", refund.Currency);
        Assert.Equal(0m, booking.PaidAmount);
        Assert.Equal(0m, await db.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => e.Amount));
    }

    // Ürün kararı 04.11.2026 (B4): eski imzalı özel tutar bağlantısı yalnız tutarı kalanın tamamına (ya da beklemedeki
    // ön ödemeye) eşitse açılır; özet ile başlatma aynı tutarı kullanır, bakiye değiştiyse reddedilir.
    [Fact]
    public async Task OldCustomLinkOpensOnlyForTheWholeBalanceAndRejectsStaleBalance()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db, total: 300, prepayment: 0);
        var provider = new Provider();
        var service = Service(db, provider);

        var piece = await service.QuotePaymentAsync(reservation.Id, "full", 80.25m);
        Assert.False(piece.Success);
        Assert.Contains("yeni bir bağlantı", piece.ErrorMessage);
        Assert.False((await service.StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr", "full", 80.25m)).Success);
        Assert.Empty(await db.Payments.ToListAsync());

        var quote = await service.QuotePaymentAsync(reservation.Id, "full", 300m);
        Assert.True(quote.Success, quote.ErrorMessage);
        Assert.Equal(("custom", 300m), (quote.Kind, quote.ChargeAmount));
        var started = await service.StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr", "full", 300m);
        Assert.True(started.Success, started.ErrorMessage);
        Assert.Equal(300m, (await db.Payments.SingleAsync()).Amount);

        reservation.PaidAmount = 250m;
        await db.SaveChangesAsync();
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", 300m)).Success);
        Assert.False((await service.StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr", "full", 300m)).Success);
        Assert.Single(await db.Payments.ToListAsync());
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "deposit", 10m)).Success);
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", 1.001m)).Success);
    }

    [Fact]
    public void DepositIsTheUnpaidPrepaymentWhileAllPendingAndBelowRemaining()
    {
        static PrepaymentDeposit.Row R(bool pending = true, decimal paid = 0, decimal total = 300, decimal pre = 100) => new(pending, paid, total, pre);
        Assert.Equal(100, PrepaymentDeposit.For([R()]));
        Assert.Equal(150, PrepaymentDeposit.For([R(), R(total: 200, pre: 50)]));
        Assert.Equal(0, PrepaymentDeposit.For([]));
        Assert.Equal(0, PrepaymentDeposit.For([R(pending: false)]));          // kesinleşmiş
        Assert.Equal(90, PrepaymentDeposit.For([R(paid: 10)]));               // kısmi ödeme: kalan ön ödeme (B4)
        Assert.Equal(0, PrepaymentDeposit.For([R(paid: 100)]));               // ön ödeme karşılanmış
        Assert.Equal(0, PrepaymentDeposit.For([R(paid: 99.5m)]));             // ₺1 altı fark yuvarlama sayılır
        Assert.Equal(0, PrepaymentDeposit.For([R(), R(pending: false)]));     // grupta biri kesinleşmiş
        Assert.Equal(0, PrepaymentDeposit.For([R(pre: 0)]));                  // ön ödeme yok
        Assert.Equal(0, PrepaymentDeposit.For([R(pre: 0.5m)]));               // ₺1 altı
        Assert.Equal(0, PrepaymentDeposit.For([R(pre: 300)]));                // tamamına eşit → yalnız tam ödeme

        // Otomatik onay koşulu: ön ödeme 0 ise her tahsilat yeter; değilse ödenen toplam ön ödemeye ulaşmalı.
        Assert.Equal(60, PrepaymentDeposit.Shortfall([R(paid: 40)]));
        Assert.False(PrepaymentDeposit.Covered([R(paid: 40)]));
        Assert.True(PrepaymentDeposit.Covered([R(paid: 100)]));
        Assert.True(PrepaymentDeposit.Covered([R(paid: 150)]));
        Assert.True(PrepaymentDeposit.Covered([R(paid: 40, pre: 0)]));
        Assert.True(PrepaymentDeposit.Covered([R(paid: 300, pre: 400)]));     // ön ödeme konaklamayı aşamaz
        Assert.False(PrepaymentDeposit.Covered([R(paid: 60), R(paid: 20, total: 200, pre: 50)]));
        Assert.True(PrepaymentDeposit.Covered([R(paid: 120), R(paid: 30, total: 200, pre: 50)]));
    }

    [Fact]
    public void AllocationIsProportionalCappedAndSumsExactly()
    {
        Assert.Equal(new decimal[] { 75, 25 }, PaymentAllocation.Split(100, [300, 100]));
        Assert.Equal(new decimal[] { 0, 100, 0 }, PaymentAllocation.Split(100, [0, 100, 0]));
        Assert.Equal(new decimal[] { 300, 100 }, PaymentAllocation.Split(500, [300, 100])); // kalanı aşan kısım yazılmaz
        var thirds = PaymentAllocation.Split(100, [33.33m, 33.33m, 33.34m]);
        Assert.Equal(100, thirds.Sum());
        var odd = PaymentAllocation.Split(99.99m, [33.335m, 33.335m, 33.33m]);
        Assert.Equal(99.99m, odd.Sum());
        Assert.All(odd.Zip(new[] { 33.335m, 33.335m, 33.33m }), p => Assert.True(p.First <= p.Second));
    }

    [Fact]
    public void CardStateFollowsPaymentRecords()
    {
        Assert.Equal(GuestCardPaymentState.None, GuestCardPaymentStates.Resolve("BankTransfer", "Pending", 0, []));
        Assert.Equal(GuestCardPaymentState.None, GuestCardPaymentStates.Resolve("CreditCard", "Confirmed", 0, []));
        Assert.Equal(GuestCardPaymentState.None, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 50, []));
        Assert.Equal(GuestCardPaymentState.Awaiting, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 0, []));
        Assert.Equal(GuestCardPaymentState.Awaiting, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 0, ["Pending", "Failed"]));
        Assert.Equal(GuestCardPaymentState.Failed, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 0, ["Failed", "Pending"]));
        Assert.Equal(GuestCardPaymentState.Checking, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 0, ["Failed", "ReviewRequired"]));
        Assert.Equal(GuestCardPaymentState.Checking, GuestCardPaymentStates.Resolve("CreditCard", "Pending", 0, ["ReviewRequired", "Success"]));
        Assert.Equal(GuestCardPaymentState.Checking, GuestCardPaymentStates.Resolve("CreditCard", "Cancelled", 0, ["ReviewRequired"]));
        Assert.Equal(GuestCardPaymentState.None, GuestCardPaymentStates.Resolve("CreditCard", "Cancelled", 0, ["ReviewRefunded"]));
    }

    [Fact]
    public async Task DepositChargesFrozenPrepaymentAndConfirmsWithLedgerRow()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db);
        var provider = new Provider();

        var (success, payment) = await StartAndComplete(db, provider, reservation.Id, "deposit", "txn-deposit");

        Assert.True(success);
        Assert.Equal(100, provider.Initialized!.Amount);
        Assert.StartsWith("Ön Ödeme — ", provider.Initialized.ItemName);
        Assert.Equal(100, payment.Amount);
        Assert.Equal(100, reservation.PaidAmount);
        Assert.Equal(ReservationStatus.Confirmed, reservation.Status);
        var entry = await db.PaymentEntries.SingleAsync();
        Assert.Equal((100m, PaymentEntryKind.Collection, (int?)payment.Id), (entry.Amount, entry.Kind, entry.PaymentId));
        Assert.Equal(1, await db.NotificationOutbox.CountAsync());
    }

    [Fact]
    public async Task ConfirmedBalanceCanBePaidOnlineAfterDeposit()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db);
        var provider = new Provider();
        Assert.True((await StartAndComplete(db, provider, reservation.Id, "deposit", "txn-1")).Success);

        // Kapora artık geçerli değil: "kapora" bağlantısı sessizce tam tutara dönüşmez.
        var again = await Service(db, provider).StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr", "deposit");
        Assert.False(again.Success);

        var (success, payment) = await StartAndComplete(db, provider, reservation.Id, "full", "txn-2");
        Assert.True(success);
        Assert.Equal(200, payment.Amount);
        Assert.Equal(300, reservation.PaidAmount);
        Assert.Equal(ReservationStatus.Confirmed, reservation.Status);
        Assert.Equal(300, await db.PaymentEntries.SumAsync(e => e.Amount));
        // Kesinleşmiş rezervasyonun kalan ödemesi "güncelleme" bildirimi olarak kuyruğa girer.
        var outbox = await db.NotificationOutbox.OrderBy(o => o.Id).ToListAsync();
        Assert.Equal(2, outbox.Count);
        Assert.Contains("\"IsUpdate\":true", outbox[1].PayloadJson);

        Assert.False((await Service(db, provider).StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr")).Success);
    }

    [Fact]
    public async Task DepositRejectedWithoutPrepaymentOrAfterCollectionAndForInvalidMode()
    {
        await using var db = Db(Memory());
        var none = await SeedReservation(db, prepayment: 0);
        var paid = await SeedReservation(db);
        paid.PaidAmount = 100; // ön ödeme karşılanmış: ayrı kapora yok
        var cancelled = await SeedReservation(db);
        cancelled.Status = ReservationStatus.Cancelled;
        await db.SaveChangesAsync();
        var provider = new Provider();
        var service = Service(db, provider);

        Assert.False((await service.StartPaymentAsync(none.Id, "https://hotel.example", "127.0.0.1", "tr", "deposit")).Success);
        Assert.False((await service.StartPaymentAsync(paid.Id, "https://hotel.example", "127.0.0.1", "tr", "deposit")).Success);
        Assert.False((await service.StartPaymentAsync(paid.Id, "https://hotel.example", "127.0.0.1", "tr", "custom")).Success);
        Assert.False((await service.StartPaymentAsync(cancelled.Id, "https://hotel.example", "127.0.0.1", "tr")).Success);
        Assert.Null(provider.Initialized);
        Assert.Empty(await db.Payments.ToListAsync());
    }

    // Ürün kararı 04.11.2026 (online ödeme testi B4): online ödeme yalnız ön ödeme (beklemede, ön ödemeli) ya da kalanın
    // tamamı, tek seferde. Ara tutar ödeme başlatılırken de reddedilir; onaydan sonra da parça ödeme yok.
    [Fact]
    public async Task OnlinePaymentIsEitherThePrepaymentOrTheWholeBalance()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db, total: 300, prepayment: 100);
        var provider = new Provider();
        var service = Service(db, provider);

        foreach (var amount in new[] { 40m, 99m, 150m, 298m })
        {
            Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", amount)).Success);
            Assert.False((await service.StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr", "full", amount)).Success);
        }
        Assert.Null(provider.Initialized);
        Assert.Empty(await db.Payments.ToListAsync());
        Assert.True((await service.QuotePaymentAsync(reservation.Id, "deposit")).Success);
        Assert.True((await service.QuotePaymentAsync(reservation.Id, "full")).Success);
        // Eski bağlantı tutarı ön ödemeye eşitse kabul edilir ve rezervasyonu onaylar.
        await CompleteCustom(db, provider, service, reservation.Id, 100m, "txn-deposit-link");
        Assert.Equal((100m, ReservationStatus.Confirmed), (reservation.PaidAmount, reservation.Status));

        // Onaylı rezervasyonda kapora yok, kalan da parça parça alınmaz.
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "deposit")).Success);
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", 20m)).Success);
        await CompleteCustom(db, provider, service, reservation.Id, 200m, "txn-rest-link");
        Assert.Equal(300m, reservation.PaidAmount);
    }

    // Elle (nakit/havale) kısmi tahsilat bu kuralın dışında: bekleyen rezervasyonda online ödeme ancak kalan ön ödemeyi ya
    // da kalanın tamamını çeker; kapora onaylar, o ana kadar ödeme yöntemi değişmez.
    [Fact]
    public async Task ManualPartialCollectionLeavesTheRestOfThePrepaymentAsOnePayment()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db, total: 300, prepayment: 100);
        reservation.PaymentMethod = PaymentMethods.BankTransfer;
        reservation.PaidAmount = 40m;
        await db.SaveChangesAsync();
        var provider = new Provider();
        var service = Service(db, provider);

        Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", 30m)).Success);
        var quote = await service.QuotePaymentAsync(reservation.Id, "deposit");
        Assert.True(quote.Success, quote.ErrorMessage);
        Assert.Equal(("deposit", 60m, 40m), (quote.Kind, quote.ChargeAmount, quote.PaidAmountTry));

        var (success, deposit) = await StartAndComplete(db, provider, reservation.Id, "deposit", "txn-rest");
        Assert.True(success);
        Assert.Equal(60m, deposit.Amount);
        Assert.Equal((100m, ReservationStatus.Confirmed, PaymentMethods.CreditCard),
            (reservation.PaidAmount, reservation.Status, reservation.PaymentMethod));
    }

    [Fact]
    public async Task WithoutPrepaymentOnlyTheWholeBalanceIsOffered()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db, total: 300, prepayment: 0);
        var provider = new Provider();
        var service = Service(db, provider);
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "deposit")).Success);
        Assert.False((await service.QuotePaymentAsync(reservation.Id, "full", 40m)).Success);
        var (success, payment) = await StartAndComplete(db, provider, reservation.Id, "full", "txn-no-deposit");
        Assert.True(success);
        Assert.Equal((300m, 300m, ReservationStatus.Confirmed), (payment.Amount, reservation.PaidAmount, reservation.Status));
    }

    [Fact]
    public async Task GroupPrepaymentIsAlsoOnePayment()
    {
        await using var db = Db(Memory());
        var first = await SeedReservation(db, total: 300, prepayment: 100, group: "GRP-B4");
        var second = await SeedReservation(db, total: 100, prepayment: 50, group: "GRP-B4");
        var provider = new Provider();
        var service = Service(db, provider);
        Assert.False((await service.QuotePaymentAsync(first.Id, "full", 100m)).Success);

        await CompleteCustom(db, provider, service, first.Id, 150m, "txn-group");
        Assert.Equal(150m, first.PaidAmount + second.PaidAmount);
        Assert.Equal((ReservationStatus.Confirmed, ReservationStatus.Confirmed), (first.Status, second.Status));
    }

    private static async Task CompleteCustom(ApplicationDbContext db, Provider provider, PaymentManagementService service,
        int reservationId, decimal amount, string txn)
    {
        var init = await service.StartPaymentAsync(reservationId, "https://hotel.example", "127.0.0.1", "tr", "full", amount);
        Assert.True(init.Success, init.ErrorMessage);
        var payment = await db.Payments.OrderByDescending(p => p.Id).FirstAsync();
        provider.Result = new PaymentResultDto { Success = true, SignatureVerified = true, Token = Token, BasketId = payment.ConversationId,
            Currency = "TRY", BasketAmount = amount, PaidAmount = amount, ProviderTransactionId = txn };
        Assert.True((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
    }

    // Tasarım T2b (Heritage CheckoutSummary): özet yan etkisizdir ve başlatmanın çekeceği tutarı gösterir.
    [Fact]
    public async Task QuoteMatchesStartAndHasNoSideEffects()
    {
        await using var db = Db(Memory());
        var first = await SeedReservation(db, total: 300, prepayment: 100, group: "GRP-quote");
        var second = await SeedReservation(db, total: 100, prepayment: 50, group: "GRP-quote");
        var single = await SeedReservation(db);
        var provider = new Provider();
        var service = Service(db, provider);

        var deposit = await service.QuotePaymentAsync(second.Id, "deposit");
        Assert.True(deposit.Success, deposit.ErrorMessage);
        Assert.Equal(("deposit", 150m, 400m, 0m, 2), (deposit.Kind, deposit.ChargeAmount, deposit.TotalAmountTry, deposit.PaidAmountTry, deposit.RoomCount));
        Assert.Null(deposit.RoomLabel); // grupta oda adı yerine "n oda"
        var full = await service.QuotePaymentAsync(single.Id);
        Assert.Equal(("full", 300m, "Test"), (full.Kind, full.ChargeAmount, full.RoomLabel));
        Assert.Null(provider.Initialized);
        Assert.Empty(await db.Payments.ToListAsync());

        Assert.True((await service.StartPaymentAsync(second.Id, "https://hotel.example", "127.0.0.1", "tr", "deposit")).Success);
        Assert.Equal(deposit.ChargeAmount, (await db.Payments.SingleAsync()).Amount);

        // Başlatmanın reddettiği bağlantıyı özet de aynı gerekçeyle reddeder.
        single.Status = ReservationStatus.Cancelled;
        await db.SaveChangesAsync();
        var rejected = await service.QuotePaymentAsync(single.Id);
        Assert.False(rejected.Success);
        Assert.Equal((await service.StartPaymentAsync(single.Id, "https://hotel.example", "127.0.0.1", "tr")).ErrorMessage, rejected.ErrorMessage);
        Assert.False((await service.QuotePaymentAsync(first.Id, "custom")).Success);
    }

    [Fact]
    public async Task GroupDepositIsSplitByRemainingAndConfirmsEveryRoom()
    {
        await using var db = Db(Memory());
        var first = await SeedReservation(db, total: 300, prepayment: 100, group: "GRP-deposit");
        var second = await SeedReservation(db, total: 100, prepayment: 50, group: "GRP-deposit");
        var provider = new Provider();

        var (success, payment) = await StartAndComplete(db, provider, second.Id, "deposit", "txn-group");

        Assert.True(success);
        Assert.Equal(150, payment.Amount);
        Assert.Equal(112.5m, first.PaidAmount);
        Assert.Equal(37.5m, second.PaidAmount);
        Assert.All(new[] { first, second }, r => Assert.Equal(ReservationStatus.Confirmed, r.Status));
        Assert.Equal(150, await db.PaymentEntries.Where(e => e.PaymentId == payment.Id).SumAsync(e => e.Amount));
    }

    [Fact]
    public async Task ChargeAboveCurrentBalanceGoesToReviewAndBlocksNewCheckout()
    {
        await using var db = Db(Memory());
        var reservation = await SeedReservation(db);
        var provider = new Provider();
        var service = Service(db, provider);
        Assert.True((await service.StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr")).Success);
        var payment = await db.Payments.SingleAsync();
        // Ödeme sayfası açıkken otel kalanın bir kısmını elle tahsil etti.
        reservation.PaidAmount = 250;
        await db.SaveChangesAsync();
        provider.Result = new PaymentResultDto { Success = true, SignatureVerified = true, Token = Token, BasketId = payment.ConversationId,
            Currency = "TRY", BasketAmount = 300, PaidAmount = 300, ProviderTransactionId = "txn-over" };

        Assert.False((await service.CompletePaymentAsync(Token, payment.ConversationId)).Success);
        Assert.Equal("ReviewRequired", (await db.Payments.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(250, (await db.Reservations.AsNoTracking().SingleAsync()).PaidAmount);
        Assert.False((await Service(db, provider).StartPaymentAsync(reservation.Id, "https://hotel.example", "127.0.0.1", "tr")).Success);
    }

    [Fact]
    public async Task CardStateLoaderReadsWholeGroupAndStaysInTenant()
    {
        var options = Memory();
        await using var db = Db(options);
        var awaiting = await SeedReservation(db);
        var failed = await SeedReservation(db);
        var groupFirst = await SeedReservation(db, group: "GRP-state");
        var groupSecond = await SeedReservation(db, group: "GRP-state");
        var transfer = await SeedReservation(db);
        transfer.PaymentMethod = PaymentMethods.BankTransfer;
        db.Payments.AddRange(
            new Payment { ReservationId = failed.Id, Provider = "Iyzico", ConversationId = "f", Amount = 300, Status = "Failed" },
            new Payment { ReservationId = groupFirst.Id, Provider = "Iyzico", ConversationId = "g", Amount = 600, Status = "ReviewRequired" });
        await db.SaveChangesAsync();
        // Başka otelde aynı Id'ye bağlı "ödeme" sonucu etkilemez.
        await using (var other = Db(options, B))
        {
            other.Payments.Add(new Payment { ReservationId = awaiting.Id, Provider = "Iyzico", ConversationId = "x", Amount = 1, Status = "ReviewRequired",
                Reservation = new Reservation { Room = new Room { Name = "B", RoomCode = "B-1" }, GuestName = "B", TotalPrice = 1 } });
            await other.SaveChangesAsync();
        }

        var states = await CardPaymentStateLoader.LoadAsync(db, await db.Reservations.ToListAsync());

        Assert.Equal(GuestCardPaymentState.Awaiting, states[awaiting.Id]);
        Assert.Equal(GuestCardPaymentState.Failed, states[failed.Id]);
        Assert.Equal(GuestCardPaymentState.Checking, states[groupFirst.Id]);
        Assert.Equal(GuestCardPaymentState.Checking, states[groupSecond.Id]);
        Assert.False(states.ContainsKey(transfer.Id));
        Assert.NotNull(CardPaymentStateLoader.Badge(GuestCardPaymentState.Failed));
        Assert.Null(CardPaymentStateLoader.Badge(GuestCardPaymentState.None));
    }

    [Fact]
    public async Task ExpiryGuardProtectsPaidReviewedAndOpenSessionsOnly()
    {
        await using var db = Db(Memory());
        var now = DateTime.UtcNow;
        var plain = await SeedReservation(db);
        var paid = await SeedReservation(db);
        paid.PaidAmount = 10;
        var reviewed = await SeedReservation(db);
        var open = await SeedReservation(db);
        var stale = await SeedReservation(db);
        var groupPaid = await SeedReservation(db, group: "GRP-guard");
        var groupMember = await SeedReservation(db, group: "GRP-guard");
        groupPaid.PaidAmount = 5;
        db.Payments.AddRange(
            new Payment { ReservationId = reviewed.Id, Provider = "Iyzico", ConversationId = "r", Amount = 1, Status = "ReviewRequired" },
            new Payment { ReservationId = open.Id, Provider = "Iyzico", ConversationId = "o", Amount = 1, Status = "Pending" },
            new Payment { ReservationId = stale.Id, Provider = "Iyzico", ConversationId = "s", Amount = 1, Status = "Failed" });
        await db.SaveChangesAsync();

        Assert.False(await ReservationExpiryGuard.IsProtectedAsync(db, plain, now));
        Assert.True(await ReservationExpiryGuard.IsProtectedAsync(db, paid, now));
        Assert.True(await ReservationExpiryGuard.IsProtectedAsync(db, reviewed, now));
        Assert.True(await ReservationExpiryGuard.IsProtectedAsync(db, open, now));
        Assert.False(await ReservationExpiryGuard.IsProtectedAsync(db, open, now.AddMinutes(31)));  // terk edilmiş oturum
        Assert.False(await ReservationExpiryGuard.IsProtectedAsync(db, stale, now));
        Assert.True(await ReservationExpiryGuard.IsProtectedAsync(db, groupMember, now));
    }

    private sealed class Provider : IPaymentService, IPaymentServiceFactory
    {
        public PaymentRequestDto? Initialized;
        public PaymentResultDto Result = new();
        public Func<PaymentRefundRequestDto, PaymentRefundResultDto>? RefundResult;
        public string ProviderName => "Iyzico";
        public IPaymentService GetActiveProvider() => this;
        public Task<PaymentInitResultDto> InitializeAsync(PaymentRequestDto request)
        {
            Initialized = request;
            return Task.FromResult(new PaymentInitResultDto { Success = true, Token = Token });
        }
        public Task<PaymentResultDto> VerifyAsync(string token) => Task.FromResult(Result);
        public Task<PaymentRefundResultDto> RefundAsync(PaymentRefundRequestDto request) => Task.FromResult(RefundResult!(request));
        public Task<PaymentRefundResultDto> CancelAsync(PaymentRefundRequestDto request) => throw new NotSupportedException();
    }
}
