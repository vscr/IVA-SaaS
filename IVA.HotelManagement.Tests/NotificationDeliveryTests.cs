using System.Reflection;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class NotificationDeliveryTests
{
    private sealed class Context : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "hotel", "Hotel", "Europe/Istanbul") : throw new InvalidOperationException();
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class Mail : IEmailService
    {
        public bool Enabled = true;
        public bool Fails;
        public bool Throws;
        public List<string> Recipients = [];
        public Task<bool> IsEnabledAsync() => Task.FromResult(Enabled);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            if (Throws) throw new InvalidOperationException("private smtp details");
            if (Fails) return Task.FromResult((false, (string?)"private smtp details"));
            Recipients.Add(toEmail);
            return Task.FromResult((true, (string?)null));
        }
    }

    public class Stub : DispatchProxy
    {
        public Func<MethodInfo, object?> Handler = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!);
        public static T For<T>(Func<MethodInfo, object?> handler) where T : class
        {
            var proxy = Create<T, Stub>();
            ((Stub)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    // Gerçek EmailService + MailConfigurationService: bildirici, otelin kendi ayarlarıyla çalışır.
    private static ServiceProvider RealMailServices(Dictionary<string, string?> siteSettings)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Context>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<Context>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SmtpSettings()));
        services.AddSingleton(Stub.For<ISiteSettingService>(_ => Task.FromResult(siteSettings)));
        services.AddScoped<IMailConfigurationService, MailConfigurationService>();
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        services.AddScoped<NotificationOutboxProcessor>();
        services.AddSingleton(Stub.For<ITranslationService>(_ => Task.FromResult(new Dictionary<string, string>())));
        services.AddSingleton(Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<NotificationOutbox> EnqueueForKind(IServiceProvider services, NotificationOutboxKind kind)
    {
        var reservation = await Seed(services, "a@example.test", DateTime.Today.AddDays(1));
        var db = services.GetRequiredService<ApplicationDbContext>();
        new NotificationOutboxService(db).Enqueue(kind, $"test:{kind}", kind switch
        {
            NotificationOutboxKind.NewReservation => new NewReservationPayload(reservation.Id, null, false),
            NotificationOutboxKind.GroupReservation => new GroupReservationPayload([reservation.Id], null, false),
            _ => new CheckInReminderPayload(DateOnly.FromDateTime(DateTime.Today))
        });
        await db.SaveChangesAsync();
        return await db.NotificationOutbox.SingleAsync();
    }

    private static async Task RunAllAttempts(IServiceProvider services, NotificationOutbox item)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var processor = services.GetRequiredService<NotificationOutboxProcessor>();
        for (var i = 0; i < NotificationOutboxProcessor.MaxAttempts && item.Status == NotificationOutboxStatus.Pending; i++)
        {
            item.AvailableAt = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
            await processor.ProcessDueAsync(default);
        }
    }

    [Theory]
    [InlineData(NotificationOutboxKind.CheckInReminders, null)]
    [InlineData(NotificationOutboxKind.NewReservation, null)]
    [InlineData(NotificationOutboxKind.GroupReservation, null)]
    [InlineData(NotificationOutboxKind.CheckInReminders, "false")]
    [InlineData(NotificationOutboxKind.NewReservation, "false")]
    public async Task HotelWithoutSmtpCompletesOnFirstAttemptWithoutFailing(NotificationOutboxKind kind, string? smtpEnabled)
    {
        // null: SMTP hiç ayarlanmamış yeni otel. "false": ayarları dolu ama otel kapatmış.
        var settings = new Dictionary<string, string?>();
        if (smtpEnabled != null)
        {
            settings["smtp_enabled"] = smtpEnabled;
            settings["smtp_host"] = "smtp.example.test";
        }
        await using var root = RealMailServices(settings);
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Context>().Id = Guid.NewGuid();
        var item = await EnqueueForKind(services, kind);

        Assert.Equal(1, await services.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(default));

        Assert.Equal(NotificationOutboxStatus.Completed, item.Status);
        Assert.Equal(1, item.AttemptCount);
        Assert.Null(item.LastError);
    }

    [Theory]
    [InlineData(NotificationOutboxKind.CheckInReminders)]
    [InlineData(NotificationOutboxKind.NewReservation)]
    public async Task EnabledSmtpWithUnreadablePasswordRetriesThenFails(NotificationOutboxKind kind)
    {
        // Otel e-posta istiyor ama parola çözülemiyor (ör. anahtar halkası değişti): bu gerçek arızadır, görünür kalmalı.
        await using var root = RealMailServices(new()
        {
            ["smtp_enabled"] = "true",
            ["smtp_host"] = "smtp.example.test",
            ["smtp_username"] = "user",
            ["smtp_from_email"] = "from@example.test",
            ["smtp_password_protected"] = "not-a-valid-protected-payload"
        });
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Context>().Id = Guid.NewGuid();
        var item = await EnqueueForKind(services, kind);

        await RunAllAttempts(services, item);

        Assert.Equal(NotificationOutboxStatus.Failed, item.Status);
        Assert.Equal(NotificationOutboxProcessor.MaxAttempts, item.AttemptCount);
        Assert.Equal("InvalidOperationException", item.LastError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealDeliveryFailureRetriesUntilFailed(bool throws)
    {
        await using var root = Services();
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Context>().Id = Guid.NewGuid();
        var mail = services.GetRequiredService<Mail>();
        mail.Fails = true;
        mail.Throws = throws;
        var item = await EnqueueForKind(services, NotificationOutboxKind.NewReservation);

        await RunAllAttempts(services, item);

        Assert.Equal(NotificationOutboxStatus.Failed, item.Status);
        Assert.Equal(NotificationOutboxProcessor.MaxAttempts, item.AttemptCount);
        Assert.Equal("InvalidOperationException", item.LastError);
        Assert.Empty(mail.Recipients);
    }

    private static ServiceProvider Services()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Context>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<Context>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddScoped<Mail>();
        services.AddScoped<IEmailService>(s => s.GetRequiredService<Mail>());
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        services.AddScoped<NotificationOutboxProcessor>();
        services.AddSingleton(Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { IsEnabled = true, Host = "smtp.example.test", ReminderDaysBefore = 2 })));
        services.AddSingleton(Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>())));
        services.AddSingleton(Stub.For<ITranslationService>(_ => Task.FromResult(new Dictionary<string, string>())));
        services.AddSingleton(Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<Reservation> Seed(IServiceProvider services, string email, DateTime date)
    {
        var db = services.GetRequiredService<ApplicationDbContext>();
        var reservation = new Reservation { GuestName = "Guest", GuestEmail = email,
            Room = new Room { Name = "Room", RoomCode = "101" },
            CheckInDate = date, CheckOutDate = date.AddDays(1), Status = ReservationStatus.Confirmed };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation;
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public async Task RealNotifierRetriesTransportFailuresInOriginalTenantScope(bool throws, bool disabled, bool group)
    {
        await using var root = Services();
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Context>().Id = Guid.NewGuid();
        var reservation = await Seed(services, "a@example.test", DateTime.Today);
        var db = services.GetRequiredService<ApplicationDbContext>();
        new NotificationOutboxService(db).Enqueue(group ? NotificationOutboxKind.GroupReservation : NotificationOutboxKind.NewReservation, "confirmation",
            group ? new GroupReservationPayload([reservation.Id], null, false) : new NewReservationPayload(reservation.Id, null, false));
        await db.SaveChangesAsync();
        var mail = services.GetRequiredService<Mail>();
        mail.Fails = true;
        mail.Throws = throws;
        mail.Enabled = !disabled;
        var processor = services.GetRequiredService<NotificationOutboxProcessor>();
        Assert.Equal(0, await processor.ProcessDueAsync(default));
        var item = await db.NotificationOutbox.SingleAsync();
        Assert.Equal(NotificationOutboxStatus.Pending, item.Status);
        Assert.Equal("InvalidOperationException", item.LastError);
        Assert.Equal(1, item.AttemptCount);
        Assert.False(services.GetRequiredService<NotificationDeliveryContext>().IsOutboxDelivery);
        item.AvailableAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        mail.Fails = mail.Throws = false;
        mail.Enabled = true;
        Assert.Equal(1, await processor.ProcessDueAsync(default));
        Assert.Equal(new[] { "a@example.test" }, mail.Recipients);
        Assert.Equal(NotificationOutboxStatus.Completed, item.Status);

        using var foreign = root.CreateScope();
        foreign.ServiceProvider.GetRequiredService<Context>().Id = Guid.NewGuid();
        await foreign.ServiceProvider.GetRequiredService<IReservationNotificationService>().NotifyNewReservationAsync(reservation.Id);
        Assert.Empty(foreign.ServiceProvider.GetRequiredService<Mail>().Recipients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedReminderUsesPersistedBusinessDateIncludingLegacyEvents(bool legacy)
    {
        await using var root = Services();
        using var scope = root.CreateScope();
        var services = scope.ServiceProvider;
        services.GetRequiredService<Context>().Id = Guid.NewGuid();
        var date = new DateOnly(2026, 1, 2);
        await Seed(services, "intended@example.test", date.AddDays(2).ToDateTime(TimeOnly.MinValue));
        await Seed(services, "wrong@example.test", date.AddDays(3).ToDateTime(TimeOnly.MinValue));
        var db = services.GetRequiredService<ApplicationDbContext>();
        new NotificationOutboxService(db).Enqueue(NotificationOutboxKind.CheckInReminders, "checkin:2026-01-02",
            legacy ? null : new CheckInReminderPayload(date));
        await db.SaveChangesAsync();
        Assert.Equal(1, await services.GetRequiredService<NotificationOutboxProcessor>().ProcessDueAsync(default));
        Assert.Equal(new[] { "intended@example.test" }, services.GetRequiredService<Mail>().Recipients);
        Assert.Null(services.GetRequiredService<NotificationDeliveryContext>().BusinessDate);
    }
}
