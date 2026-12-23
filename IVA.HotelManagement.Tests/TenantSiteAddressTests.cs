using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace IVA.HotelManagement.Tests;

/// <summary>Testlerde sabit otel adresi (gerçek kural <see cref="TenantSiteAddressRule"/>).</summary>
public sealed class FixedSiteAddress(string? baseUrl) : ITenantSiteAddress
{
    public Task<string?> GetBaseUrlAsync(CancellationToken ct = default) => Task.FromResult(baseUrl);
}

// 16.11.2026: otel sahibi site adresini girmez; bütün mutlak bağlantılar platformdaki otel adresinden üretilir
// (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"). site_base_url ayarı okunmaz.
public sealed class TenantSiteAddressTests
{
    private static readonly Guid HotelA = Guid.Parse("aaaaaaaa-1111-4000-8000-00000000000a");
    private static readonly Guid HotelB = Guid.Parse("bbbbbbbb-1111-4000-8000-00000000000b");
    private static readonly Guid HotelC = Guid.Parse("cccccccc-1111-4000-8000-00000000000c");

    private static TenantSiteAddressRule.Domain D(string host, bool primary = true, bool verified = true) => new(host, primary, verified);

    // ================= kural =================

    [Fact]
    public void SubdomainOnlyIsServedOverHttpsWithoutPort()
    {
        var host = TenantSiteAddressRule.PickHost([D("prova.ivapms.com")]);
        Assert.Equal("https://prova.ivapms.com", TenantSiteAddressRule.BaseUrl(host, null));
        // Canlıda istek şeması/portu (proxy arkasında http:8080 gibi) adresi değiştirmez.
        Assert.Equal("https://prova.ivapms.com",
            TenantSiteAddressRule.BaseUrl(host, new RequestOrigin("http", "prova.ivapms.com", 8080, HotelA)));
    }

    [Fact]
    public void VerifiedPrimaryCustomDomainWinsOverPlatformSubdomain()
    {
        Assert.Equal("otelim.com", TenantSiteAddressRule.PickHost([D("prova.ivapms.com", primary: false), D("otelim.com")]));
        Assert.Equal("otelim.com", TenantSiteAddressRule.PickHost([D("otelim.com"), D("prova.ivapms.com", primary: false)]));
        // Doğrulanmamış özel alan adı trafik almaz; doğrulanmış alt alan adı kullanılır.
        Assert.Equal("prova.ivapms.com", TenantSiteAddressRule.PickHost([D("otelim.com", verified: false), D("prova.ivapms.com", primary: false)]));
    }

    [Fact]
    public void WithoutVerifiedDomainOnlyTheSameHotelsRequestCanStandIn()
    {
        Assert.Null(TenantSiteAddressRule.PickHost([]));
        Assert.Null(TenantSiteAddressRule.PickHost([D("taslak.ivapms.com", verified: false)]));
        Assert.Null(TenantSiteAddressRule.BaseUrl(null, null));
        Assert.Equal("https://legacy.example.com:8443",
            TenantSiteAddressRule.BaseUrl(null, new RequestOrigin("https", "legacy.example.com", 8443, HotelA)));
    }

    [Theory]
    [InlineData("fresh-a.localhost", "http", 5123, null, "http://fresh-a.localhost:5123")]
    [InlineData("fresh-a.localhost", null, null, null, "http://fresh-a.localhost")]
    [InlineData("fresh-a.localhost", null, null, 5110, "http://fresh-a.localhost:5110")]
    [InlineData("otel-a.test", "https", 443, null, "https://otel-a.test")]
    [InlineData("localhost", "http", 80, null, "http://localhost")]
    public void LocalHostKeepsTheRequestSchemeAndPort(string domain, string? scheme, int? port, int? localPort, string expected)
    {
        var request = scheme == null ? null : new RequestOrigin(scheme, domain, port, HotelA);
        Assert.Equal(expected, TenantSiteAddressRule.BaseUrl(domain, request, localPort));
        // Başka bir host'tan gelen istek yerel adresin portunu belirlemez.
        Assert.Equal(localPort is null ? "http://" + domain : $"http://{domain}:{localPort}",
            TenantSiteAddressRule.BaseUrl(domain, new RequestOrigin("https", "panel.localhost", 9999, HotelA), localPort));
    }

    // ================= servis (veritabanı) =================

    private sealed class Context : ITenantContext
    {
        public Guid Id { get; set; }
        public bool IsResolved => Id != Guid.Empty;
        public TenantIdentity Tenant => IsResolved ? new(Id, "hotel", "Hotel " + Id.ToString("N")[..4], "Europe/Istanbul") : throw new InvalidOperationException();
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    private sealed class Origin(RequestOrigin? current) : IRequestOriginAccessor
    {
        public RequestOrigin? Current { get; } = current;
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

    private static ServiceProvider Services(RequestOrigin? request = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<Context>();
        services.AddScoped<ITenantContext>(s => s.GetRequiredService<Context>());
        services.AddScoped(s => new ApplicationDbContext(options, s.GetRequiredService<ITenantContext>()));
        services.AddSingleton<IRequestOriginAccessor>(new Origin(request));
        services.AddScoped<ITenantSiteAddress, TenantSiteAddress>();
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<Mail>();
        services.AddScoped<IEmailService>(s => s.GetRequiredService<Mail>());
        services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(
            _ => Task.FromResult(new SmtpSettings { IsEnabled = true, Host = "smtp.example.test", AdminEmail = "staff@example.test" })));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>
        {
            ["site_name"] = "Platform Address Otel", ["logo_url"] = "/uploads/branding/logo.png"
        })));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ITranslationService>(_ => Task.FromResult(new Dictionary<string, string>())));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ILanguageService>(_ => Task.FromResult<LanguageDto?>(null)));
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static AsyncServiceScope Hotel(ServiceProvider root, Guid tenantId)
    {
        var scope = root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<Context>().Id = tenantId;
        return scope;
    }

    private static async Task SeedAsync(ServiceProvider root, Guid tenantId, string? host, bool verified = true)
    {
        await using var scope = Hotel(root, tenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Tenants.Add(new Tenant { Id = tenantId, Slug = "h" + tenantId.ToString("N")[..6], Name = "Hotel", IsActive = true });
        if (host != null)
            db.TenantDomains.Add(new TenantDomain { TenantId = tenantId, Host = host, IsPrimary = true, VerifiedAt = verified ? DateTime.UtcNow : null });
        await db.SaveChangesAsync();
    }

    private static async Task<string?> AddressAsync(ServiceProvider root, Guid tenantId)
    {
        await using var scope = Hotel(root, tenantId);
        return await scope.ServiceProvider.GetRequiredService<ITenantSiteAddress>().GetBaseUrlAsync();
    }

    private static async Task<ServiceProvider> ThreeHotelsAsync(RequestOrigin? request = null)
    {
        var root = Services(request);
        await SeedAsync(root, HotelA, "otel-a.ivapms.com");
        await SeedAsync(root, HotelB, "otel-b.com.tr");
        await SeedAsync(root, HotelC, null);
        return root;
    }

    [Fact]
    public async Task EveryHotelGetsOnlyItsOwnPlatformAddressAndNeverAnotherHotelsRequestHost()
    {
        // Arka plan işi (istek yok): A ve B kendi adresini alır, adresi olmayan C için bağlantı üretilmez.
        await using (var root = await ThreeHotelsAsync())
        {
            Assert.Equal("https://otel-a.ivapms.com", await AddressAsync(root, HotelA));
            Assert.Equal("https://otel-b.com.tr", await AddressAsync(root, HotelB));
            Assert.Null(await AddressAsync(root, HotelC));
        }
        // B'nin isteği sürerken A ve C'nin adresi hesaplanırsa B'nin host'u ödünç alınmaz.
        await using (var root = await ThreeHotelsAsync(new RequestOrigin("https", "otel-b.com.tr", null, HotelB)))
        {
            Assert.Equal("https://otel-a.ivapms.com", await AddressAsync(root, HotelA));
            Assert.Null(await AddressAsync(root, HotelC));
        }
        // Platform konsolu isteği hiçbir otele bağlı değildir (TenantId yok).
        await using (var root = await ThreeHotelsAsync(new RequestOrigin("https", "panel.ivapms.com", null, null)))
            Assert.Null(await AddressAsync(root, HotelC));
        // Adresi olmayan otelin kendi isteğinde istek adresi kullanılır.
        await using (var root = await ThreeHotelsAsync(new RequestOrigin("http", "eski-otel.localhost", 5000, HotelC)))
            Assert.Equal("http://eski-otel.localhost:5000", await AddressAsync(root, HotelC));
    }

    [Fact]
    public async Task UnverifiedAddressIsNotLinkedAndAPlatformAddressChangeIsFollowed()
    {
        await using var root = Services();
        await SeedAsync(root, HotelA, "otel-a.ivapms.com", verified: false);
        Assert.Null(await AddressAsync(root, HotelA));

        await using (var scope = Hotel(root, HotelA))
        {
            var catalog = scope.ServiceProvider.GetRequiredService<TenantCatalogService>();
            var domain = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().TenantDomains.SingleAsync(d => d.TenantId == HotelA);
            await catalog.VerifyDomainAsync(HotelA, domain.Id);
        }
        Assert.Equal("https://otel-a.ivapms.com", await AddressAsync(root, HotelA));

        // Platformda özel alan adına geçilip doğrulanınca bağlantılar kendiliğinden yeni adrese döner.
        Guid newDomain;
        await using (var scope = Hotel(root, HotelA))
            newDomain = (await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().ChangeAddressAsync(HotelA, "www.otel-a.com.tr")).Id;
        Assert.Null(await AddressAsync(root, HotelA)); // yeni adres doğrulanana kadar bağlantı yok, eski adres de bırakıldı
        await using (var scope = Hotel(root, HotelA))
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().VerifyDomainAsync(HotelA, newDomain);
        Assert.Equal("https://www.otel-a.com.tr", await AddressAsync(root, HotelA));
    }

    // ================= e-posta ve PDF =================

    private static async Task<(int Id, string Token, string Guest, string Staff)> SendConfirmedMailAsync(ServiceProvider root, Guid tenantId)
    {
        await using var scope = Hotel(root, tenantId);
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var checkIn = DateTime.Today.AddDays(5);
        var reservation = new Reservation
        {
            GuestName = "Synthetic Guest", GuestEmail = "guest@example.test", Room = new Room { Name = "Room", RoomCode = "101" },
            CheckInDate = checkIn, CheckOutDate = checkIn.AddDays(2), Status = ReservationStatus.Confirmed, TotalPrice = 2000,
            GuestAccessToken = "tok" + Guid.NewGuid().ToString("N")
        };
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        await sp.GetRequiredService<IReservationNotificationService>().NotifyNewReservationAsync(reservation.Id);
        var sent = sp.GetRequiredService<Mail>().Sent;
        return (reservation.Id, reservation.GuestAccessToken!, Assert.Single(sent, m => m.To == "guest@example.test").Body,
            Assert.Single(sent, m => m.To == "staff@example.test").Body);
    }

    [Fact]
    public async Task ConfirmationMailLinksUseTheHotelsPlatformAddress()
    {
        await using var root = await ThreeHotelsAsync();
        var (id, token, guest, staff) = await SendConfirmedMailAsync(root, HotelA);

        Assert.Contains($"href='https://otel-a.ivapms.com/Reservation/ConfirmationPdf/{id}?t={token}'", guest);
        Assert.Contains($"href='https://otel-a.ivapms.com/Reservation/Track?t={token}'", guest);
        Assert.Contains("<img src='https://otel-a.ivapms.com/uploads/branding/logo.png'", guest);
        Assert.Contains($"href='https://otel-a.ivapms.com/Admin/ReservationManagement/Detail/{id}'", staff);
        foreach (var body in new[] { guest, staff })
        {
            Assert.DoesNotContain("example.com", body);
            Assert.DoesNotContain("otel-b", body);
            Assert.DoesNotContain("href='/", body);
        }
    }

    [Fact]
    public async Task WithoutPlatformAddressBackgroundMailPrintsNoRelativeOrPlaceholderLinks()
    {
        await using var root = await ThreeHotelsAsync();
        var (_, _, guest, staff) = await SendConfirmedMailAsync(root, HotelC);

        foreach (var body in new[] { guest, staff })
        {
            Assert.DoesNotContain("example.com", body);
            Assert.DoesNotContain("href='/", body);
            Assert.DoesNotContain("ConfirmationPdf", body);
            Assert.DoesNotContain("Reservation/Track", body);
            Assert.DoesNotContain("Admin/ReservationManagement", body);
            Assert.DoesNotContain("<img", body);
        }
    }

    [Fact]
    public async Task ConfirmationPdfRoomsLinkUsesThePlatformAddress()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var root = await ThreeHotelsAsync();
        foreach (var (tenantId, expected, other) in new[] { (HotelA, "https://otel-a.ivapms.com/en/Room", "otel-b"), (HotelB, "https://otel-b.com.tr/en/Room", "otel-a") })
        {
            await using var scope = Hotel(root, tenantId);
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            var reservation = new Reservation
            {
                GuestName = "Synthetic Guest", Room = new Room { Name = "Room", RoomCode = "P1" }, Status = ReservationStatus.Confirmed,
                CheckInDate = DateTime.Today.AddDays(3), CheckOutDate = DateTime.Today.AddDays(5), TotalPrice = 1000
            };
            db.Reservations.Add(reservation);
            await db.SaveChangesAsync();
            var service = new ReservationPdfService(db, sp.GetRequiredService<ITranslationService>(), sp.GetRequiredService<ISiteSettingService>(),
                sp.GetRequiredService<ITenantSiteAddress>());
            var bytes = await service.GenerateConfirmationPdfAsync(reservation.Id, "en");
            Assert.NotNull(bytes);
            using var pdf = PdfDocument.Open(bytes);
            var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
            Assert.Contains(expected, text);
            Assert.DoesNotContain(other, text);
            Assert.DoesNotContain("example.com", text);
        }
    }

    // ================= kaynak koruması =================

}
