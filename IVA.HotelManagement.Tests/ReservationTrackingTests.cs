using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

/// <summary>
/// Tasarım T2c: misafir takip sayfası (Heritage <c>ReservationTrackingService</c>). Erişim yalnız misafir belirteciyle ve
/// tenant içinde; beklemedeki ödenmemiş rezervasyon doğrudan iptal olur, diğerlerinde talep kayda yazılır ve
/// yöneticiye kuyruk üzerinden bildirilir.
/// </summary>
public sealed class ReservationTrackingTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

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

    private static ReservationService Reservations(ApplicationDbContext db)
    {
        var rooms = new RoomRepository(db);
        var cache = new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), new Context(db.CurrentTenantId));
        return new ReservationService(new ReservationRepository(db), rooms, new RoomPricingService(new RoomPricingRepository(db), rooms),
            new BlockedDateService(db, cache), Stub.For<ITranslator>(_ => ""), new ExtraServiceService(db), cache, db);
    }

    private static ReservationTrackingService Service(ApplicationDbContext db, List<(string To, string Subject, string Html)>? sent = null)
    {
        var mail = Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { AdminEmail = "owner@hotel-a.test" }));
        var settings = Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>()));
        // Panel bağlantısı platform adresinden (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi").
        return new ReservationTrackingService(db, Reservations(db), new NotificationOutboxService(db), new RecordingEmail(sent ?? new()),
            mail, settings, NullLogger<ReservationTrackingService>.Instance, new FixedSiteAddress("https://hotel-a.test"));
    }

    private static async Task<Reservation> Seed(ApplicationDbContext db, ReservationStatus status = ReservationStatus.Pending,
        decimal paid = 0, string? group = null, string? token = null, string? email = "guest@example.com", string? phone = "+90 (555) 111 22 33",
        int checkInDays = 5)
    {
        var reservation = new Reservation
        {
            Room = new Room { Name = "Oda " + Guid.NewGuid().ToString("N")[..4], RoomCode = Guid.NewGuid().ToString("N")[..8] },
            GuestName = "Misafir", GuestCount = 2, ChildCount = 1, TotalPrice = 1000, PaidAmount = paid, Status = status,
            PaymentMethod = PaymentMethods.BankTransfer, ExternalId = group, GuestAccessToken = token, GuestEmail = email, GuestPhone = phone,
            CheckInDate = DateTime.Today.AddDays(checkInDays), CheckOutDate = DateTime.Today.AddDays(checkInDays + 2)
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation;
    }

    [Fact]
    public void ReservationCodeParsesGuestInput()
    {
        Assert.Equal("#RES-00012", ReservationCode.Format(12));
        Assert.Equal("#ELW-00012", ReservationCode.FromSettings(new Dictionary<string, string?>
            { [ReservationCode.SettingKey] = " -ELW- " }, 12));
        Assert.Equal("#00012", ReservationCode.FromSettings(new Dictionary<string, string?>
            { [ReservationCode.SettingKey] = "" }, 12));
        Assert.Equal("#RES-00012", ReservationCode.FromSettings(new Dictionary<string, string?>(), 12));
        foreach (var input in new[] { "#RES-00012", "RES-12", "00012", "12", " 12 ", "١٢" })
            Assert.True(ReservationCode.TryParse(input, out var id) && id == 12, input);
        foreach (var input in new[] { null, "", "RES-", "abc", "0", "99999999999" })
            Assert.False(ReservationCode.TryParse(input, out _), input);
    }

    [Fact]
    public async Task TrackingNeedsMatchingTokenWithinTenantAndSumsGroup()
    {
        var options = Memory();
        await using var db = Db(options);
        var token = GuestAccessTokens.Create();
        var first = await Seed(db, ReservationStatus.Confirmed, paid: 400, group: "GRP-track", token: token);
        var second = await Seed(db, ReservationStatus.Confirmed, paid: 100, group: "GRP-track", token: token);
        db.Payments.Add(new Payment { ReservationId = second.Id, Provider = "Iyzico", ConversationId = "c", Amount = 100, RefundedAmount = 40, Status = "Success" });
        await db.SaveChangesAsync();
        var service = Service(db);

        var dto = await service.GetByAccessTokenAsync(token);
        Assert.NotNull(dto);
        Assert.Equal((first.Id, true, 2, 2000m, 500m, 40m, 4, 2), (dto.ReservationId, dto.IsGroup, dto.Rooms.Count, dto.TotalPrice, dto.PaidAmount,
            dto.RefundedTotal, dto.GuestCount, dto.ChildCount));
        Assert.False(dto.DirectCancel);
        Assert.Null(await service.GetByAccessTokenAsync(null));
        Assert.Null(await service.GetByAccessTokenAsync("wrong"));

        // Başka otelde aynı belirteç hiçbir şey açmaz.
        await using var other = Db(options, B);
        Assert.Null(await Service(other).GetByAccessTokenAsync(token));
    }

    [Fact]
    public async Task LookupMatchesEmailOrPhoneOnlyInsideTenant()
    {
        var options = Memory();
        await using var db = Db(options);
        var reservation = await Seed(db);
        var service = Service(db);

        Assert.Equal(reservation.GuestAccessToken, await service.FindAccessTokenAsync(reservation.Id, " GUEST@example.com "));
        Assert.Equal(reservation.GuestAccessToken, await service.FindAccessTokenAsync(reservation.Id, "0555 111 22 33"));
        Assert.Null(await service.FindAccessTokenAsync(reservation.Id, "other@example.com"));
        Assert.Null(await service.FindAccessTokenAsync(reservation.Id, "1 22 33"));       // 10 haneden kısa telefon
        Assert.Null(await service.FindAccessTokenAsync(reservation.Id + 1, "guest@example.com"));
        await using var other = Db(options, B);
        Assert.Null(await Service(other).FindAccessTokenAsync(reservation.Id, "guest@example.com"));
    }

    [Fact]
    public async Task UnpaidPendingGroupIsCancelledDirectlyAndAdminsNotified()
    {
        await using var db = Db(Memory());
        var token = GuestAccessTokens.Create();
        var first = await Seed(db, group: "GRP-cancel", token: token);
        var second = await Seed(db, group: "GRP-cancel", token: token);
        var sent = new List<(string To, string Subject, string Html)>();
        var service = Service(db, sent);
        Assert.True((await service.GetByAccessTokenAsync(token))!.DirectCancel);

        Assert.Equal((true, "cancelled_direct"), await service.RequestCancellationAsync(token, "Planlarımız değişti"));

        var rows = await db.Reservations.AsNoTracking().ToListAsync();
        Assert.All(rows, r => Assert.Equal(ReservationStatus.Cancelled, r.Status));
        Assert.All(rows, r => Assert.NotNull(r.CancellationRequestedAt));
        var outbox = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(NotificationOutboxKind.GuestCancellation, outbox.Kind);
        var payload = JsonSerializer.Deserialize<GuestCancellationPayload>(outbox.PayloadJson!)!;
        Assert.Equal((first.Id, true), (payload.ReservationId, payload.AlreadyCancelled));

        await service.NotifyAdminsAsync(first.Id, alreadyCancelled: true);
        var mail = Assert.Single(sent);
        Assert.Equal("owner@hotel-a.test", mail.To);
        Assert.StartsWith("İPTAL EDİLDİ (misafir): #RES-", mail.Subject);
        Assert.Contains("Planlarımız değişti", mail.Html);

        // İptal edilmiş grupta ikinci istek bir şey değiştirmez.
        Assert.Equal((false, "not_cancellable"), await service.RequestCancellationAsync(token, null));
        Assert.Equal(1, await db.NotificationOutbox.CountAsync());
        Assert.Equal(second.ExternalId, first.ExternalId);
    }

    [Fact]
    public async Task PaidOrConfirmedReservationOnlyRecordsRequestOnce()
    {
        await using var db = Db(Memory());
        var paidPending = await Seed(db, paid: 200);
        var confirmed = await Seed(db, ReservationStatus.Confirmed);
        var sent = new List<(string To, string Subject, string Html)>();
        var service = Service(db, sent);

        // SaaS farkı: ödeme alınmış beklemedeki kayıt doğrudan iptal edilmez.
        Assert.False((await service.GetByAccessTokenAsync(paidPending.GuestAccessToken))!.DirectCancel);
        Assert.Equal((true, "cancel_requested"), await service.RequestCancellationAsync(paidPending.GuestAccessToken, null));
        Assert.Equal((false, "already_requested"), await service.RequestCancellationAsync(paidPending.GuestAccessToken, "tekrar"));

        var longMessage = "<b>" + new string('x', 600);
        Assert.Equal((true, "cancel_requested"), await service.RequestCancellationAsync(confirmed.GuestAccessToken, longMessage));

        var rows = await db.Reservations.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        Assert.Equal(new[] { ReservationStatus.Pending, ReservationStatus.Confirmed }, rows.Select(r => r.Status));
        Assert.Equal(ReservationTrackingService.MaxMessageLength, rows[1].CancellationRequestMessage!.Length);
        Assert.Equal(2, await db.NotificationOutbox.CountAsync(x => x.Kind == NotificationOutboxKind.GuestCancellation));
        Assert.NotNull((await service.GetByAccessTokenAsync(confirmed.GuestAccessToken))!.CancellationRequestedAt);

        await service.NotifyAdminsAsync(confirmed.Id, alreadyCancelled: false);
        var mail = Assert.Single(sent);
        Assert.StartsWith("İPTAL TALEBİ: #RES-", mail.Subject);
        Assert.Contains("&lt;b&gt;", mail.Html);       // misafir metni kodlanır
        Assert.DoesNotContain("<b>xxx", mail.Html);
        Assert.Contains($"https://hotel-a.test/Admin/ReservationManagement/Detail/{confirmed.Id}", mail.Html);
    }

    [Fact]
    public async Task ClosedOrPastOrUnknownReservationCannotBeCancelled()
    {
        await using var db = Db(Memory());
        var cancelled = await Seed(db, ReservationStatus.Cancelled);
        var checkedOut = await Seed(db, ReservationStatus.CheckedOut);
        var past = await Seed(db, ReservationStatus.Confirmed, checkInDays: -10);
        var service = Service(db);

        Assert.Equal((false, "not_cancellable"), await service.RequestCancellationAsync(cancelled.GuestAccessToken, null));
        Assert.Equal((false, "not_cancellable"), await service.RequestCancellationAsync(checkedOut.GuestAccessToken, null));
        Assert.Equal((false, "not_cancellable"), await service.RequestCancellationAsync(past.GuestAccessToken, null));
        Assert.Equal((false, "not_found"), await service.RequestCancellationAsync("wrong", null));
        Assert.Equal((false, "not_found"), await service.RequestCancellationAsync(null, null));
        Assert.Empty(await db.NotificationOutbox.ToListAsync());
    }

    [Fact]
    public async Task ExpectedStatusKeepsAConfirmedBookingFromGuestCancel()
    {
        await using var db = Db(Memory());
        var reservation = await Seed(db, ReservationStatus.Confirmed);
        var (ok, _) = await Reservations(db).UpdateStatusAsync(reservation.Id, ReservationStatus.Cancelled,
            expectedCurrent: ReservationStatus.Pending);
        Assert.False(ok);
        Assert.Equal(ReservationStatus.Confirmed, (await db.Reservations.AsNoTracking().SingleAsync()).Status);
    }

    private sealed class RecordingEmail(List<(string To, string Subject, string Html)> sent) : IEmailService
    {
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            sent.Add((toEmail, subject, htmlBody));
            return Task.FromResult<(bool, string?)>((true, null));
        }

        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
    }
}
