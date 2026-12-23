using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026: panelden açılan rezervasyon Confirmed ama ödemesiz (PaidAmount 0) olabilir. Misafir e-postası ve onay
// sayfası "Ödemeniz alındı" yalnız gerçekten ödeme kaydı varsa der; yoksa "Rezervasyonunuz onaylandı" der.
public sealed class ConfirmedGuestMailPaymentTextTests
{
    private const string PaidTr = "Ödemeniz alındı, sizi ağırlamaktan mutluluk duyacağız.";
    private const string UnpaidTr = "Rezervasyonunuz onaylandı, sizi ağırlamaktan mutluluk duyacağız.";
    private const string GuestEmail = "guest@example.test";

    private sealed class Context : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "paid-text", "Paid Text Tenant", "Europe/Istanbul") : throw new InvalidOperationException();
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class Mail : IEmailService
    {
        public readonly List<(string To, string Subject, string Body)> Sent = [];
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            Sent.Add((toEmail, subject, htmlBody));
            return Task.FromResult((true, (string?)null));
        }
    }

    private static ServiceProvider Services(Dictionary<string, string>? translations = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Context>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<Context>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddScoped<Mail>();
        services.AddScoped<IEmailService>(s => s.GetRequiredService<Mail>());
        services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(
            _ => Task.FromResult(new SmtpSettings { IsEnabled = true, Host = "smtp.example.test", AdminEmail = "staff@example.test" })));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>
        {
            ["site_name"] = "Paid Text Otel"
        })));
        services.AddSingleton<ITenantSiteAddress>(new FixedSiteAddress("https://paid-text.example.com"));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ITranslationService>(
            _ => Task.FromResult(translations ?? new Dictionary<string, string>())));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static Reservation NewReservation(ReservationStatus status, decimal paid, string roomCode = "101")
    {
        var checkIn = DateTime.Today.AddDays(5);
        return new Reservation
        {
            GuestName = "Synthetic Guest", GuestEmail = GuestEmail, Room = new Room { Name = "Room " + roomCode, RoomCode = roomCode },
            CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), Status = status, TotalPrice = 2000, PaidAmount = paid
        };
    }

    private static async Task<string> GuestMailAsync(Reservation reservation, Dictionary<string, string>? translations = null)
    {
        await using var root = Services(translations);
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<Context>().Id = Guid.NewGuid();
        var db = sp.GetRequiredService<ApplicationDbContext>();
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        await sp.GetRequiredService<IReservationNotificationService>().NotifyNewReservationAsync(reservation.Id);

        return Assert.Single(sp.GetRequiredService<Mail>().Sent, m => m.To == GuestEmail).Body;
    }

    private static async Task<string> GroupGuestMailAsync(params Reservation[] reservations)
    {
        await using var root = Services();
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<Context>().Id = Guid.NewGuid();
        var db = sp.GetRequiredService<ApplicationDbContext>();
        db.Reservations.AddRange(reservations);
        await db.SaveChangesAsync();

        await sp.GetRequiredService<IReservationNotificationService>()
            .NotifyGroupReservationAsync(reservations.Select(r => r.Id).ToList());

        return Assert.Single(sp.GetRequiredService<Mail>().Sent, m => m.To == GuestEmail).Body;
    }

    [Fact]
    public async Task ConfirmedWithoutPaymentDoesNotClaimPaymentWasReceived()
    {
        var body = await GuestMailAsync(NewReservation(ReservationStatus.Confirmed, paid: 0));

        Assert.Contains(UnpaidTr, body);
        Assert.DoesNotContain("Ödemeniz alındı", body);
        Assert.Contains("Rezervasyonunuz Onaylandı!", body);
    }

    [Fact]
    public async Task ConfirmedWithPaymentKeepsThePaymentReceivedText()
    {
        var body = await GuestMailAsync(NewReservation(ReservationStatus.Confirmed, paid: 500));

        Assert.Contains(PaidTr, body);
        Assert.DoesNotContain(UnpaidTr, body);
    }

    [Fact]
    public async Task PendingReservationTextIsUnchanged()
    {
        var body = await GuestMailAsync(NewReservation(ReservationStatus.Pending, paid: 0));

        Assert.Contains("En kısa sürede sizinle iletişime geçeceğiz.", body);
        Assert.DoesNotContain("Ödemeniz alındı, sizi", body);
        Assert.DoesNotContain(UnpaidTr, body);
    }

    [Fact]
    public async Task UnpaidTextComesFromItsOwnTranslationKey()
    {
        var en = new Dictionary<string, string>
        {
            ["email.new_reservation.message_confirmed"] = "Your payment has been received, we look forward to hosting you.",
            ["email.new_reservation.message_confirmed_unpaid"] = "Your reservation is confirmed, we look forward to hosting you."
        };

        var unpaid = await GuestMailAsync(NewReservation(ReservationStatus.Confirmed, paid: 0), en);
        var paid = await GuestMailAsync(NewReservation(ReservationStatus.Confirmed, paid: 100), en);

        Assert.Contains("Your reservation is confirmed, we look forward to hosting you.", unpaid);
        Assert.DoesNotContain("Your payment has been received", unpaid);
        Assert.Contains("Your payment has been received, we look forward to hosting you.", paid);
    }

    [Fact]
    public async Task GroupWithoutAnyPaymentDoesNotClaimPaymentWasReceived()
    {
        var body = await GroupGuestMailAsync(
            NewReservation(ReservationStatus.Confirmed, paid: 0, roomCode: "101"),
            NewReservation(ReservationStatus.Confirmed, paid: 0, roomCode: "102"));

        Assert.Contains(UnpaidTr, body);
        Assert.DoesNotContain("Ödemeniz alındı", body);
    }

    [Fact]
    public async Task GroupWithPaymentOnAnyRoomKeepsThePaymentReceivedText()
    {
        var body = await GroupGuestMailAsync(
            NewReservation(ReservationStatus.Confirmed, paid: 0, roomCode: "101"),
            NewReservation(ReservationStatus.Confirmed, paid: 300, roomCode: "102"));

        Assert.Contains(PaidTr, body);
        Assert.DoesNotContain(UnpaidTr, body);
    }

    [Fact]
    public async Task ConfirmationNotificationKeepsCentsInSingleAndGroupTotals()
    {
        var reservation = NewReservation(ReservationStatus.Confirmed, 700.25m);
        reservation.TotalPrice = 1399.50m;
        var single = await GuestMailAsync(reservation);
        Assert.Contains("₺1.399,50", single);
        Assert.DoesNotContain("₺1.400", single);
        var first = NewReservation(ReservationStatus.Confirmed, 700.25m, "201");
        first.TotalPrice = 1399.50m;
        var second = NewReservation(ReservationStatus.Confirmed, 0, "202");
        second.TotalPrice = 1000;
        var group = await GroupGuestMailAsync(first, second);
        Assert.Contains("₺1.399,50", group);
        Assert.Contains("₺2.399,50", group);
    }

    // ---------- Çeviri anahtarları mevcut otellere ----------

    private static async Task<(Language Tr, Language En, Language Ar)> SeedLanguagesAsync(ApplicationDbContext ctx)
    {
        var tr = await ctx.Languages.FirstOrDefaultAsync(l => l.Code == "tr")
            ?? ctx.Languages.Add(new Language { Code = "tr", Name = "Türkçe", IsActive = true, IsDefault = true, DisplayOrder = 1 }).Entity;
        var en = await ctx.Languages.FirstOrDefaultAsync(l => l.Code == "en")
            ?? ctx.Languages.Add(new Language { Code = "en", Name = "İngilizce", IsActive = true, DisplayOrder = 2 }).Entity;
        var ar = await ctx.Languages.FirstOrDefaultAsync(l => l.Code == "ar")
            ?? ctx.Languages.Add(new Language { Code = "ar", Name = "Arapça", IsActive = true, IsRtl = true, DisplayOrder = 3 }).Entity;
        await ctx.SaveChangesAsync();
        return (tr, en, ar);
    }

    private static async Task AssertNewKeysAddedAndEditsKeptAsync(ApplicationDbContext ctx)
    {
        var (tr, en, ar) = await SeedLanguagesAsync(ctx);
        // Mevcut otel: eski anahtar var ve otel metni düzenlemiş; yeni anahtarlar yok.
        ctx.Translations.Add(new Translation
        {
            LanguageId = tr.Id, Key = "email.new_reservation.message_confirmed", Value = "Otelin kendi metni", Section = "email"
        });
        await ctx.SaveChangesAsync();

        await LanguageSeedData.SeedMissingTranslationsAsync(ctx);

        string Value(Language lang, string key) =>
            ctx.Translations.AsNoTracking().Single(t => t.LanguageId == lang.Id && t.Key == key).Value;

        Assert.Equal("Otelin kendi metni", Value(tr, "email.new_reservation.message_confirmed"));
        Assert.Equal(UnpaidTr, Value(tr, "email.new_reservation.message_confirmed_unpaid"));
        Assert.Equal("Your reservation is confirmed, we look forward to hosting you.", Value(en, "email.new_reservation.message_confirmed_unpaid"));
        Assert.Equal("تم تأكيد حجزك، يسعدنا استضافتك.", Value(ar, "email.new_reservation.message_confirmed_unpaid"));
        Assert.Equal("Rezervasyonunuz onaylandı. Sizi ağırlamaktan mutluluk duyacağız.", Value(tr, "confirmation.confirmed_subtitle_unpaid"));
        Assert.Equal("Your reservation is confirmed. We look forward to hosting you.", Value(en, "confirmation.confirmed_subtitle_unpaid"));
        Assert.Equal("تم تأكيد حجزك. يسعدنا استضافتك.", Value(ar, "confirmation.confirmed_subtitle_unpaid"));

        // İkinci açılış hiçbir şey çoğaltmaz.
        var count = await ctx.Translations.CountAsync();
        await LanguageSeedData.SeedMissingTranslationsAsync(ctx);
        Assert.Equal(count, await ctx.Translations.CountAsync());
    }

    [Fact]
    public async Task NewKeysReachAnExistingHotelWithoutTouchingItsEdits()
    {
        await using var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("paid-text-seed-" + Guid.NewGuid()).Options,
            IVA.HotelManagement.Infrastructure.Services.Tenancy.SingleTenantCompatibility.CreateContext());
        await AssertNewKeysAddedAndEditsKeptAsync(ctx);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task NewKeysReachAnExistingHotelOnPostgreSql()
    {
        var database = "IVA_PaidText_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenantId = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.Add(new Tenant { Id = tenantId, Slug = "paid-text", Name = "Paid Text", IsActive = true });
            await platform.SaveChangesAsync();

            await using var hotel = new ApplicationDbContext(options, new TestTenant(tenantId));
            await AssertNewKeysAddedAndEditsKeptAsync(hotel);
        }
        finally
        {
            await platform.Database.EnsureDeletedAsync();
        }
    }

    // ---------- Onay sayfası ----------

    [Fact]
    public void ConfirmationPageClaimsPaymentOnlyWhenSomethingWasPaid()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "IVA.HotelManagement.slnx"))
               && !File.Exists(Path.Combine(dir.FullName, "IVA.HotelManagement.sln")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var view = File.ReadAllText(Path.Combine(dir!.FullName, "IVA.HotelManagement.Web", "Views", "Reservation", "Confirmation.cshtml"));

        Assert.Contains("paidAllRooms > 0", view);
        Assert.Contains("? T[\"confirmation.confirmed_subtitle\"]", view);
        Assert.Contains("CancelledText(\"confirmation.confirmed_subtitle_unpaid\", \"Rezervasyonunuz onaylandı. Sizi ağırlamaktan mutluluk duyacağız.\"", view);
    }

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
