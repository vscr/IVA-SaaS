using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 06.11.2026: Tema R1, test 9 (docs/THEME_REDESIGN.md §5, karar §12-8): misafir e-postası otelin ana rengini, otomatik
// yazı rengini, logosunu ve adını taşır; personel e-postaları nötr panel rengindedir. Eski sabit yeşil (#2C5530) yok.
public sealed class ThemeMailBrandTests
{
    private sealed class Context : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "ceviz", "Ceviz Tenant", "Europe/Istanbul") : throw new InvalidOperationException();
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

    private static ServiceProvider Services(Dictionary<string, string?> settings, string? siteAddress)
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
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(settings)));
        services.AddSingleton<ITenantSiteAddress>(new FixedSiteAddress(siteAddress));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ITranslationService>(_ => Task.FromResult(new Dictionary<string, string>())));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<(string Guest, string Staff)> SendNewReservationAsync(Dictionary<string, string?> settings,
        string? siteAddress = "https://ceviz-otel.test")
    {
        await using var root = Services(settings, siteAddress);
        using var scope = root.CreateScope();
        var sp = scope.ServiceProvider;
        sp.GetRequiredService<Context>().Id = Guid.NewGuid();
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var checkIn = DateTime.Today.AddDays(5);
        var reservation = new Reservation
        {
            GuestName = "Synthetic Guest", GuestEmail = "guest@example.test", Room = new Room { Name = "Room", RoomCode = "101" },
            CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), Status = ReservationStatus.Confirmed, TotalPrice = 2000
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();

        await sp.GetRequiredService<IReservationNotificationService>().NotifyNewReservationAsync(reservation.Id);

        var sent = sp.GetRequiredService<Mail>().Sent;
        return (Assert.Single(sent, m => m.To == "guest@example.test").Body, Assert.Single(sent, m => m.To == "staff@example.test").Body);
    }

    private static Dictionary<string, string?> Ceviz() => new()
    {
        ["site_name"] = "Ceviz Otel",
        ["logo_url"] = "/uploads/branding/logo.png",
        [ThemeCatalog.KeyPrimary] = "#4A3728", [ThemeCatalog.KeyAccent] = "#D4956A", [ThemeCatalog.KeyBg] = "#FDF8F4",
        [ThemeCatalog.KeySurface] = "#FFFFFF", [ThemeCatalog.KeyText] = "#2A1F18", [ThemeCatalog.KeyMuted] = "#8A6A55",
        [ThemeCatalog.KeyBorder] = "#EAD8C8", [ThemeCatalog.KeyFontHeading] = "Raleway", [ThemeCatalog.KeyFontBody] = "Nunito",
    };

    [Fact]
    public async Task GuestMailCarriesHotelColorLogoAndNameWhileStaffMailStaysNeutral()
    {
        var (guest, staff) = await SendNewReservationAsync(Ceviz());

        Assert.Contains("background:#4A3728; padding:18px 30px;", guest);
        Assert.Contains("<img src='https://ceviz-otel.test/uploads/branding/logo.png' alt='Ceviz Otel'", guest);
        Assert.Contains("Ceviz Otel", guest);
        Assert.DoesNotContain("Hotel Management.", guest);
        Assert.DoesNotContain("#2C5530", guest);

        Assert.Contains("background:#1B2A4A; padding:18px 30px;", staff);
        Assert.DoesNotContain("#4A3728", staff);
        Assert.DoesNotContain("<img", staff);
        Assert.DoesNotContain("#2C5530", staff);
    }

    [Theory]
    [InlineData("#F4E3B0", "#141414")]
    [InlineData("#7C5C3E", "#FFFFFF")]
    public async Task GuestHeaderWithoutLogoUsesAutomaticInkAndTitleStaysReadableOnWhite(string primary, string ink)
    {
        var settings = Ceviz();
        settings["logo_url"] = null;
        settings[ThemeCatalog.KeyPrimary] = primary;
        var (guest, _) = await SendNewReservationAsync(settings);

        Assert.Contains($"background:{primary}; padding:18px 30px;", guest);
        Assert.Contains($"<span style='color:{ink}; font-size:22px; font-weight:700; letter-spacing:1px;'>Ceviz Otel</span>", guest);
        Assert.DoesNotContain("<img", guest);
        // Başlık rengi beyaz kartta en az 3:1 (büyük metin).
        var title = ThemeContrast.Suggest(primary, ThemeContrast.White, 3.0);
        Assert.True(ThemeContrast.Ratio(title, ThemeContrast.White) >= 3.0);
        Assert.Contains($"color:{title}", guest);
    }

    [Theory]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("uploads/logo.png", null)]
    [InlineData("https://cdn.ceviz-otel.test/logo.png", "https://cdn.ceviz-otel.test/logo.png")]
    public async Task LogoIsOnlyPrintedWithAnAbsoluteWebAddress(string logo, string? expected)
    {
        var settings = Ceviz();
        settings["logo_url"] = logo;
        var (guest, _) = await SendNewReservationAsync(settings);
        if (expected == null) Assert.DoesNotContain("<img", guest);
        else Assert.Contains($"<img src='{expected}'", guest);

        // Otelin platform adresi yoksa göreli logo basılmaz (yer tutucu adrese düşülmez).
        settings["logo_url"] = "/uploads/logo.png";
        (guest, _) = await SendNewReservationAsync(settings, siteAddress: null);
        Assert.DoesNotContain("<img", guest);
    }

    [Fact]
    public void SourceHasNoFixedGreenAndStaffColorIsTheNeutralPanelColor()
    {
        var src = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Application", "Services", "ReservationNotificationService.cs"));
        Assert.DoesNotContain("#2C5530", src);
        Assert.Contains("internal const string StaffPrimary = \"#1B2A4A\";", src);
        Assert.DoesNotContain("EmailHeader(dir)}", src);
    }
}
