using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Stub = IVA.HotelManagement.Tests.NotificationDeliveryTests.Stub;

namespace IVA.HotelManagement.Tests;

// 14.11.2026: sağlayıcı giden SMTP portunu sessizce düşürünce panel işlemi ~2 dk takılıyordu (nginx 504).
// Gönderim süre sınırı + hata türüne göre mesaj (EmailService) ve istekte gönderilmeyen bildirimler (outbox).
public sealed class SmtpTimeoutAndQueuedNotificationTests
{
    private static readonly TimeSpan ShortTotal = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShortStep = TimeSpan.FromSeconds(1);

    private static EmailService Email(string host, int port) => new(
        Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings
        {
            IsEnabled = true, Host = host, Port = port, Username = "user", Password = "secret",
            FromEmail = "otel@example.test", FromName = "Otel", SecurityMode = "StartTls"
        })),
        NullLogger<EmailService>.Instance, ShortTotal, ShortStep);

    [Fact]
    public async Task SilentServerTimesOutWithinTheBudgetAndSaysTheHostIsUnreachable()
    {
        // TCP bağlantısını kabul eden ama hiç SMTP selamı göndermeyen sunucu: yanıtsız düşen port gibi bekletir.
        var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        try
        {
            var port = ((IPEndPoint)silent.LocalEndpoint).Port;
            var watch = Stopwatch.StartNew();
            var (success, error) = await Email("127.0.0.1", port).SendEmailAsync("misafir@example.test", "Misafir", "Konu", "<p>x</p>");
            watch.Stop();

            Assert.False(success);
            Assert.Equal(EmailService.ConnectError("127.0.0.1", port), error);
            Assert.StartsWith("SMTP sunucusuna bağlanılamadı (127.0.0.1:" + port + ")", error);
            Assert.DoesNotContain("secret", error);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), "Süre sınırı aşıldı: " + watch.Elapsed);
        }
        finally { silent.Stop(); }
    }

    [Fact]
    public async Task ClosedPortFailsFastWithTheConnectMessage()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop(); // artık kimse dinlemiyor: bağlantı reddedilir

        var (success, error) = await Email("127.0.0.1", port).SendEmailAsync("misafir@example.test", "Misafir", "Konu", "<p>x</p>");

        Assert.False(success);
        Assert.Equal(EmailService.ConnectError("127.0.0.1", port), error);
    }

    public static TheoryData<Exception, EmailService.FailureKind> Failures() => new()
    {
        { new TimeoutException(), EmailService.FailureKind.Timeout },
        { new OperationCanceledException(), EmailService.FailureKind.Timeout },
        { new SocketException((int)SocketError.TimedOut), EmailService.FailureKind.Connect },
        { new SocketException((int)SocketError.ConnectionRefused), EmailService.FailureKind.Connect },
        { new AuthenticationException("535 5.7.8 rejected"), EmailService.FailureKind.Auth },
        { new SslHandshakeException("handshake"), EmailService.FailureKind.Tls },
        { new IOException("wrapped", new SocketException((int)SocketError.HostUnreachable)), EmailService.FailureKind.Connect },
        { new InvalidOperationException("other"), EmailService.FailureKind.Other },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void FailuresAreClassifiedByType(Exception ex, EmailService.FailureKind expected) =>
        Assert.Equal(expected, EmailService.Classify(ex));

    [Theory]
    [InlineData(EmailService.FailureKind.Connect, false, "connect")]
    [InlineData(EmailService.FailureKind.Timeout, false, "connect")]
    [InlineData(EmailService.FailureKind.Timeout, true, "generic")]
    [InlineData(EmailService.FailureKind.Auth, true, "auth")]
    [InlineData(EmailService.FailureKind.Tls, false, "tls")]
    [InlineData(EmailService.FailureKind.Other, true, "generic")]
    public void EachKindHasItsOwnMessage(EmailService.FailureKind kind, bool connected, string expected)
    {
        var message = EmailService.ErrorMessage(kind, connected, "smtp.gmail.com", 587);
        Assert.Equal(expected switch
        {
            "connect" => "SMTP sunucusuna bağlanılamadı (smtp.gmail.com:587). Sunucudan bu porta çıkış kapalı olabilir; barındırma sağlayıcınızdan SMTP çıkış izni isteyin.",
            "auth" => "SMTP kullanıcı adı veya parola kabul edilmedi. Gmail için uygulama şifresi kullanın.",
            "tls" => "Güvenli bağlantı kurulamadı; Bağlantı güvenliği ayarını (STARTTLS / SSL/TLS) kontrol edin.",
            _ => EmailService.GenericError
        }, message);
    }

    // Uygulama şifresi ipucu yalnız Gmail sunucusunda gösterilir; diğer sağlayıcılarda yanıltıcıdır.
    [Theory]
    [InlineData("smtp.gmail.com", true)]
    [InlineData("SMTP.GMAIL.COM", true)]
    [InlineData(" smtp.gmail.com. ", true)]
    [InlineData("smtp.googlemail.com", true)]
    [InlineData("gmail.com", true)]
    [InlineData("smtp.yandex.com", false)]
    [InlineData("mail.example.test", false)]
    [InlineData("smtp.office365.com", false)]
    [InlineData("gmail.com.evil.test", false)]
    [InlineData("notgmail.com", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void AppPasswordHintOnlyForGmail(string? host, bool gmail)
    {
        var message = EmailService.ErrorMessage(EmailService.FailureKind.Auth, true, host ?? "", 587);
        Assert.Equal(gmail, EmailService.IsGmailHost(host));
        Assert.StartsWith("SMTP kullanıcı adı veya parola kabul edilmedi.", message);
        if (gmail)
            Assert.Equal("SMTP kullanıcı adı veya parola kabul edilmedi. Gmail için uygulama şifresi kullanın.", message);
        else
        {
            Assert.Equal("SMTP kullanıcı adı veya parola kabul edilmedi.", message);
            Assert.DoesNotContain("Gmail", message);
        }
    }

    // ---------- İstekte gönderilmeyen bildirimler ----------

    private sealed class HotelScope : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "hotel", "Hotel", "Europe/Istanbul") : throw new InvalidOperationException();
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class Mail : IEmailService
    {
        public List<(string To, string Subject)> Sent = [];
        public bool Enabled = true;
        public Task<bool> IsEnabledAsync() => Task.FromResult(Enabled);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject));
            return Task.FromResult((true, (string?)null));
        }
    }

    // Uygulamadaki kayıtla aynı: arayüz kuyruğa yazan sarmalayıcı, outbox asıl bildiriciyi kullanır.
    private static ServiceProvider Services()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<HotelScope>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<HotelScope>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddScoped<Mail>();
        services.AddScoped<IEmailService>(s => s.GetRequiredService<Mail>());
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<NotificationOutboxService>();
        services.AddScoped<NotificationOutboxProcessor>();
        services.AddScoped<ReservationNotificationService>();
        services.AddScoped<IReservationNotificationService, QueuedReservationNotificationService>();
        services.AddSingleton(Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { IsEnabled = true, Host = "smtp.example.test" })));
        services.AddSingleton(Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>())));
        services.AddSingleton(Stub.For<ITranslationService>(_ => Task.FromResult(new Dictionary<string, string>())));
        services.AddSingleton(Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task StatusChangeIsQueuedInTheRequestAndDeliveredByTheOutboxInTheSameTenant()
    {
        await using var root = Services();
        var tenant = Guid.NewGuid();
        int reservationId;
        using (var request = root.CreateScope())
        {
            var services = request.ServiceProvider;
            services.GetRequiredService<HotelScope>().Id = tenant;
            var db = services.GetRequiredService<ApplicationDbContext>();
            var reservation = new Reservation { GuestName = "Misafir", GuestEmail = "misafir@example.test",
                Room = new Room { Name = "Suit 402", RoomCode = "402" },
                CheckInDate = DateTime.Today.AddDays(3), CheckOutDate = DateTime.Today.AddDays(5), Status = ReservationStatus.Cancelled };
            db.Reservations.Add(reservation);
            await db.SaveChangesAsync();
            reservationId = reservation.Id;

            // İstek: e-posta gönderilmez, otelin outbox'ına tek satır yazılır.
            await services.GetRequiredService<IReservationNotificationService>()
                .NotifyStatusChangedAsync(reservationId, "Confirmed", "Cancelled");
            Assert.Empty(services.GetRequiredService<Mail>().Sent);
            var row = await db.NotificationOutbox.SingleAsync();
            Assert.Equal(NotificationOutboxKind.StatusChanged, row.Kind);
            Assert.Equal(tenant, row.TenantId);
            Assert.Equal(new StatusChangedPayload(reservationId, "Confirmed", "Cancelled", null),
                JsonSerializer.Deserialize<StatusChangedPayload>(row.PayloadJson!));
            Assert.DoesNotContain("misafir", row.IdempotencyKey);
        }

        // Arka plan: aynı otelin kapsamında işlenir ve misafire durum e-postası gider.
        using (var job = root.CreateScope())
        {
            var services = job.ServiceProvider;
            services.GetRequiredService<HotelScope>().Id = tenant;
            Assert.Equal(1, await services.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(default));
            Assert.Equal("misafir@example.test", Assert.Single(services.GetRequiredService<Mail>().Sent).To);
            var row = await services.GetRequiredService<ApplicationDbContext>().NotificationOutbox.SingleAsync();
            Assert.Equal(NotificationOutboxStatus.Completed, row.Status);
        }
    }

    [Fact]
    public async Task NewAndGroupReservationsAreQueuedWithTheExistingKinds()
    {
        await using var root = Services();
        using var request = root.CreateScope();
        var services = request.ServiceProvider;
        services.GetRequiredService<HotelScope>().Id = Guid.NewGuid();
        var notifier = services.GetRequiredService<IReservationNotificationService>();

        await notifier.NotifyNewReservationAsync(5, "en");
        await notifier.NotifyGroupReservationAsync([6, 7], "tr", isUpdate: true);

        Assert.Empty(services.GetRequiredService<Mail>().Sent);
        var rows = await services.GetRequiredService<ApplicationDbContext>().NotificationOutbox.OrderBy(x => x.Id).ToListAsync();
        Assert.Equal([NotificationOutboxKind.NewReservation, NotificationOutboxKind.GroupReservation], rows.Select(r => r.Kind));
        Assert.Equal(new NewReservationPayload(5, "en", false), JsonSerializer.Deserialize<NewReservationPayload>(rows[0].PayloadJson!));
        var group = JsonSerializer.Deserialize<GroupReservationPayload>(rows[1].PayloadJson!)!;
        Assert.Equal([6, 7], group.ReservationIds);
        Assert.True(group.IsUpdate);
    }

    [Fact]
    public async Task WithoutATenantTheNotificationIsStillSentDirectly()
    {
        await using var root = Services();
        using var request = root.CreateScope();
        var services = request.ServiceProvider;
        // Tenant çözülmemiş: outbox yazımı reddedilir, bildirim kaybolmaz (eski yol: doğrudan gönderim).
        await services.GetRequiredService<IReservationNotificationService>().NotifyStatusChangedAsync(99, "Pending", "Confirmed");
        Assert.Empty(services.GetRequiredService<ApplicationDbContext>().ChangeTracker.Entries<NotificationOutbox>());
    }

    [Fact]
    public async Task HotelWithoutSmtpQueuesNothingAndSendsNothing()
    {
        await using var root = Services();
        using var request = root.CreateScope();
        var services = request.ServiceProvider;
        services.GetRequiredService<HotelScope>().Id = Guid.NewGuid();
        services.GetRequiredService<Mail>().Enabled = false;
        var notifier = services.GetRequiredService<IReservationNotificationService>();

        await notifier.NotifyNewReservationAsync(5);
        await notifier.NotifyGroupReservationAsync([6, 7]);
        await notifier.NotifyStatusChangedAsync(5, "Pending", "Confirmed");

        Assert.Empty(services.GetRequiredService<Mail>().Sent);
        Assert.False(await services.GetRequiredService<ApplicationDbContext>().NotificationOutbox.AnyAsync());
    }
}
