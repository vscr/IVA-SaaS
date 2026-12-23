extern alias WebHost;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Hosting = WebHost::IVA.HotelManagement.Web.Extensions.ServiceCollectionExtensions;
using Pipeline = WebHost::IVA.HotelManagement.Web.Extensions.ApplicationBuilderExtensions;

namespace IVA.HotelManagement.Tests;

// prova.ivapms.com yeni müşteri provasının (02.11.2026) bulguları.
public sealed class NewCustomerRehearsalFindingsTests
{
    private const string Iban = "TR000000000000000000000009";

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task GuestIsOfferedOnlyMethodsItCanPayAndOwnerSeesWhenNoneIsLeft()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "pay-offer", setupCompleted: true);
        using var guest = host.Client(hotel.Host);
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var bare = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.DoesNotContain("value=\"BankTransfer\"", bare);
        Assert.DoesNotContain("value=\"WesternUnion\"", bare);
        Assert.Contains("id=\"rwNoPaymentMethod\"", bare);
        Assert.Contains("id=\"noGuestPaymentNotice\"", await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard"));
        using (var refused = await PostBookingAsync(guest, bare, hotel.RoomId))
            Assert.False(JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("success").GetBoolean());

        await SetAsync(host, hotel.Id, "payment_bank_iban", Iban);
        await SetAsync(host, hotel.Id, "payment_bank_account_holder", "<b>Hesap</b> Sahibi");
        var offered = await IsolatedSaasHost.PageAsync(guest, "/Reservation/Create");
        Assert.Contains("value=\"BankTransfer\"", offered);
        Assert.DoesNotContain("value=\"WesternUnion\"", offered);
        Assert.DoesNotContain("id=\"rwNoPaymentMethod\"", offered);
        Assert.DoesNotContain("id=\"noGuestPaymentNotice\"", await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard"));

        using var created = await PostBookingAsync(guest, offered, hotel.RoomId);
        using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.True(json.RootElement.GetProperty("success").GetBoolean(), json.RootElement.ToString());
        var confirmation = await IsolatedSaasHost.PageAsync(guest, json.RootElement.GetProperty("redirectUrl").GetString()!);
        Assert.Contains("id=\"offlinePaymentDetails\"", confirmation);
        Assert.Contains(Iban, confirmation);
        Assert.DoesNotContain("<b>Hesap</b>", confirmation);

        // SMTP'siz otel: bildirim kuyruğa girmez; sahibi rezervasyonu panelin onay kuyruğunda görür.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var booking = await db.Reservations.SingleAsync();
            Assert.Equal(ReservationStatus.Pending, booking.Status);
            Assert.False(await db.NotificationOutbox.AnyAsync(x => x.Kind == NotificationOutboxKind.NewReservation));
            var panel = await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard");
            Assert.Contains("data-pending=\"1\"", panel);
            // Acente A-0/A-a: Acenteler sayfasının onay bölümü yalnız acente taleplerini listeler; havale bekleyen web rezervasyonu
            // Bugün ekranında (yukarıda) ve Rezervasyonlar listesinde görünür.
            Assert.DoesNotContain("Synthetic Guest", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency")));
            Assert.Contains("Synthetic Guest", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ReservationManagement")));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelShowsHotelTimeAndOneMoneyFormat()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "clock-money", setupCompleted: true);
        var created = new DateTime(2026, 3, 10, 16, 59, 0, DateTimeKind.Utc);
        int id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Tenants.SingleAsync(t => t.Id == hotel.Id)).TimeZoneId = "Asia/Tokyo";
            var booking = new Reservation
            {
                RoomId = hotel.RoomId, GuestName = "Synthetic Guest", GuestCount = 1, TotalPrice = 2000, PaidAmount = 1000,
                CheckInDate = new DateTime(2026, 3, 11), CheckOutDate = new DateTime(2026, 3, 12), Status = ReservationStatus.Confirmed, Currency = "TL"
            };
            db.Reservations.Add(booking);
            await db.SaveChangesAsync();
            id = booking.Id;
            await db.Reservations.Where(r => r.Id == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, created));
        }

        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var detail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{id}"));
        Assert.Contains("11.03.2026 01:59", detail); // Tokyo UTC+9, 16:59 UTC ertesi gün
        Assert.DoesNotContain("10.03.2026 16:59", detail);
        var list = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/ReservationManagement"));
        Assert.Contains("11.03.26", list);

        var report = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Report?year=2026"));
        Assert.Contains("₺2.000,00", report);
        Assert.DoesNotContain("₺2,000", report);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepeatedOrStaleLoginPostNeverEndsOnABlankPage()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "login-twice", setupCompleted: true);
        using var browser = host.Client(hotel.Host);
        var form = await IsolatedSaasHost.PageAsync(browser, "/Admin/Login");
        var body = new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = IsolatedSaasHost.Input(form, "__RequestVerificationToken"),
            ["Email"] = hotel.Email, ["Password"] = IsolatedSaasHost.Password
        };
        using (var first = await browser.PostAsync("/Admin/Login", new FormUrlEncodedContent(body)))
            Assert.Equal(HttpStatusCode.Redirect, first.StatusCode);
        // Çift gönderim: ikinci POST ilkinin açtığı oturumla, anonim belirteçle gelir.
        using (var second = await browser.PostAsync("/Admin/Login", new FormUrlEncodedContent(body)))
        {
            Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
            Assert.Contains("Admin/Dashboard", second.Headers.Location!.OriginalString);
            await IsolatedSaasHost.PageAsync(browser, second.Headers.Location!.OriginalString);
        }

        // Geçersiz belirteçle doğru şifre oturum açmaz (login CSRF) ve kullanıcı açıklamalı forma döner.
        using var fresh = host.Client(hotel.Host);
        await IsolatedSaasHost.PageAsync(fresh, "/Admin/Login");
        body["__RequestVerificationToken"] = "stale";
        using (var stale = await fresh.PostAsync("/Admin/Login", new FormUrlEncodedContent(body)))
        {
            Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
            var page = WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync());
            Assert.Contains("süresi doldu", page);
            Assert.False(string.IsNullOrEmpty(IsolatedSaasHost.Input(page, "__RequestVerificationToken")));
        }
        using (var panel = await fresh.GetAsync("/Admin/Dashboard"))
            Assert.Equal(HttpStatusCode.Redirect, panel.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ComingSoonNamesTheHotelNotTheSeedPlaceholder()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "soon-hotel", setupCompleted: false);
        using var guest = host.Client(hotel.Host);
        using var page = await guest.GetAsync("/Hazirlaniyor");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        var html = WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync());
        Assert.Contains("<title>Synthetic soon-hotel — Yakında</title>", html);
        Assert.DoesNotContain("Hotel Management", html);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AntiforgeryCookieFollowsForwardedHttpsWithoutBreakingPlainHttp()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await SeedAsync(host, "cookie-flag", setupCompleted: true);
        using var client = host.Client(hotel.Host);

        using var viaProxy = new HttpRequestMessage(HttpMethod.Get, "/Admin/Login");
        viaProxy.Headers.Add("X-Forwarded-For", "203.0.113.9");
        viaProxy.Headers.Add("X-Forwarded-Proto", "https");
        using (var secure = await client.SendAsync(viaProxy))
            Assert.Contains(AntiforgeryCookies(secure), c => c.Contains("secure", StringComparison.OrdinalIgnoreCase));

        using var direct = host.Client(hotel.Host);
        using var plain = await direct.GetAsync("/Admin/Login");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        Assert.DoesNotContain(AntiforgeryCookies(plain), c => c.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task HstsIsWrittenForHttpsSeenThroughTheProxy()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Tenancy:EnableMultiTenantHosting"] = "true";
        Hosting.AddForwardedHeaderSupport(builder.Services, builder.Configuration);
        await using var app = builder.Build();
        Pipeline.UseForwardedHeadersAndTransportSecurity(app);
        app.MapGet("/", () => "ok");
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };

        async Task<bool> HasHsts(bool forwarded)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Host = "hotel.example.test";
            if (forwarded) { request.Headers.Add("X-Forwarded-For", "203.0.113.9"); request.Headers.Add("X-Forwarded-Proto", "https"); }
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return response.Headers.Contains("Strict-Transport-Security");
        }

        Assert.True(await HasHsts(forwarded: true));
        Assert.False(await HasHsts(forwarded: false));
    }

    // Tutar kültürsüz biçimlenirse Linux'ta 2,000.00 basılır; bu test Windows'ta da (süreç kültürü tr-TR) yakalar.
    [Fact]
    public void ProductCodeDoesNotFormatNumbersWithTheServerCulture()
    {
        var offenders = new[] { "IVA.HotelManagement.Web", "IVA.HotelManagement.Application" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), project), "*.*", SearchOption.AllDirectories))
            .Where(file => file.EndsWith(".cshtml") || file.EndsWith(".cs"))
            .Where(file => !Regex.IsMatch(file, @"[\\/](bin|obj)[\\/]"))
            .SelectMany(file => File.ReadLines(file).Select(line => (file, line)))
            .Where(x => Regex.IsMatch(x.line, @"\.ToString\(""N[0-2]""\)|:N[0-2]\}"))
            .Select(x => Path.GetFileName(x.file) + ": " + x.line.Trim())
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void MoneyFormatIgnoresTheThreadCulture()
    {
        var saved = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            Assert.Equal("2.000", MoneyFormat.N0(2000m));
            Assert.Equal("2.000,50", MoneyFormat.N2(2000.5m));
            Assert.Equal("2.000,00", 2000m.ToString("N2", MoneyFormat.Culture));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void GuestEmailCarriesTheEncodedBankAccount()
    {
        var t = new Dictionary<string, string>();
        Assert.Equal("", ReservationNotificationService.BankDetailsHtml(new Dictionary<string, string?>(), t));
        var html = ReservationNotificationService.BankDetailsHtml(new Dictionary<string, string?>
        {
            ["payment_bank_iban"] = Iban, ["payment_bank_account_holder"] = "<b>Sahip</b>"
        }, t);
        Assert.Contains("IBAN: " + Iban, html);
        Assert.DoesNotContain("<b>", html);
    }

    private static IEnumerable<string> AntiforgeryCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Where(c => c.StartsWith(".AspNetCore.Antiforgery", StringComparison.Ordinal))
            : [];

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "IVA.HotelManagement.Web"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static Task<HttpResponseMessage> PostBookingAsync(HttpClient guest, string form, int roomId) =>
        guest.PostAsync("/Reservation/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = IsolatedSaasHost.Input(form, "__RequestVerificationToken"),
            ["RoomId"] = roomId.ToString(), ["CheckInDate"] = DateTime.Today.AddDays(30).ToString("yyyy-MM-dd"),
            ["CheckOutDate"] = DateTime.Today.AddDays(32).ToString("yyyy-MM-dd"), ["GuestName"] = "Synthetic Guest",
            ["GuestPhone"] = "5550000000", ["GuestEmail"] = "guest@example.test", ["GuestCount"] = "2",
            ["PaymentMethod"] = PaymentMethods.BankTransfer, ["AcceptTerms"] = "true",
            ["TermsVersion"] = IsolatedSaasHost.Input(form, "TermsVersion"), ["ExpectedTotal"] = "2000",
            ["ClientRequestId"] = Guid.NewGuid().ToString("N")
        }));

    private static async Task SetAsync(IsolatedSaasHost host, Guid tenant, string key, string value)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(key, value);
    }

    private static async Task<(Guid Id, string Host, string Email, int RoomId)> SeedAsync(IsolatedSaasHost host, string slug, bool setupCompleted)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        if (setupCompleted) await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { RoomCode = "101", Name = "Synthetic Room", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return (result.Tenant.Id, domain.Host, email, room.Id);
    }
}
