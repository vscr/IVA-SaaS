using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Acente A-0 (16.11.2026) HTTP turu, yerel PostgreSQL ile (IVA_RUN_SQL_TESTS=1):
//   • Portal: misafir adında ', " ve </script> olan talep sayfayı bozmaz; ad Razor tarafından kodlanır ve metin olarak gösterilir.
//   • "Bekleyen Acente Onayları": yalnız acente talebi; eski sürümle onay reddedilir, güncel sürümle onaylanır.
//   • Acente oda fiyatı kaydı (eski formdaki breakfastPrice dahil) odanın kahvaltı fiyatını değiştirmez.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyA0PortalEncodingApprovalsVersionAndBreakfastSideEffect()
    {
        var notifications = new AgencyNotices();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        {
            services.AddSingleton<IReservationNotificationService>(notifications);
            services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { AdminEmail = "synthetic@example.test" })));
        });
        var a = await HotelAsync(host, "agency-a0"); await EnableAgencyAsync(host, a);
        var agency = await SeedAgencyAsync(host, a, "Synthetic A0", "0000000031", 700, false);
        int webPending;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Rooms.SingleAsync()).BreakfastPricePerPersonPerNight = 150;
            var web = new Reservation { RoomId = a.Room, GuestName = "Synthetic Web Pending", GuestCount = 2, CheckInDate = Day.AddDays(20),
                CheckOutDate = Day.AddDays(21), Status = ReservationStatus.Pending, Source = ReservationSources.Direct,
                PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = 1000 };
            db.Reservations.Add(web);
            await db.SaveChangesAsync();
            webPending = web.Id;
        }

        // 1) Portal: tehlikeli karakterli misafir adı.
        const string hostile = "O'Brien \"Q\" </script><script>alert(1)</script>";
        using var portal = host.Client(a.Host);
        using (var login = await IsolatedSaasHost.PostAsync(portal, "/Agency/Login", "/Agency/Login", new() { ["phone"] = "0000000031", ["password"] = IsolatedSaasHost.Password }))
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        var form = AgencyForm(a.Room); form["GuestName"] = hostile;
        using (var created = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Reserve", form)) Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        var html = await IsolatedSaasHost.PageAsync(portal, "/Agency?tab=reservations");
        Assert.DoesNotContain("<script>alert(1)", html);
        Assert.DoesNotContain("onclick=\"openCancelModal", html);
        Assert.DoesNotContain("onclick=\"openEditModal", html);
        foreach (Match script in Regex.Matches(html, "<script\\b[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
            Assert.DoesNotContain("Brien", script.Groups[1].Value);
        Assert.Equal(hostile, WebUtility.HtmlDecode(Regex.Match(html, "class=\"agency-guest-name\">([^<]*)</h2>").Groups[1].Value));

        int request;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            request = (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.SingleAsync(r => r.AgencyId == agency.Id)).Id;
        }

        // 2) Onay sayfası: yalnız acente talebi; sürüm kontrollü onay.
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        // Acente A-a: onay bölümü /Admin/Agency sayfasında; eski onay adresi (Approvals/Approve) çalışmaya devam eder.
        const string approvals = "/Admin/Agency";
        var listRaw = await IsolatedSaasHost.PageAsync(owner, approvals);
        var list = WebUtility.HtmlDecode(listRaw);
        Assert.Contains("O'Brien", list);
        Assert.DoesNotContain("Synthetic Web Pending", list);
        Assert.DoesNotContain("<script>alert(1)", listRaw);
        var staleVersion = IsolatedSaasHost.Input(listRaw, "version");
        Assert.False(string.IsNullOrEmpty(staleVersion));

        // Sayfa açıkken acente talebi düzenledi: eski sürümle onay reddedilir, talep beklemede kalır.
        var changed = AgencyForm(a.Room); changed["GuestName"] = hostile; changed["CheckOutDate"] = Day.AddDays(3).ToString("yyyy-MM-dd");
        using (var update = await IsolatedSaasHost.PostAsync(portal, "/Agency", $"/Agency/Update/{request}", changed)) Assert.Equal(HttpStatusCode.Redirect, update.StatusCode);
        const string approve = "/Admin/ReservationManagement/Approvals/Approve";
        using (var stale = await IsolatedSaasHost.PostAsync(owner, approvals, approve, new() { ["id"] = request.ToString(), ["version"] = staleVersion }))
            Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, a, request));
        var afterStale = await IsolatedSaasHost.PageAsync(owner, approvals);
        Assert.Contains("Talep bu sayfa açıldıktan sonra değişti", WebUtility.HtmlDecode(afterStale));

        // Web rezervasyonu bu yoldan onaylanamaz; eksik sürüm 400.
        using (var notAgency = await IsolatedSaasHost.PostAsync(owner, approvals, approve, new() { ["id"] = webPending.ToString(), ["version"] = "x" }))
            Assert.Equal(HttpStatusCode.Redirect, notAgency.StatusCode);
        Assert.Contains("acente talebi değil", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, approvals)));
        using (var missing = await IsolatedSaasHost.PostAsync(owner, approvals, approve, new() { ["id"] = request.ToString() }))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        // Güncel sürümle onaylanır.
        var fresh = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, approvals), "version");
        Assert.NotEqual(staleVersion, fresh);
        using (var ok = await IsolatedSaasHost.PostAsync(owner, approvals, approve, new() { ["id"] = request.ToString(), ["version"] = fresh }))
            Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal(ReservationStatus.Confirmed, await StatusAsync(host, a, request));
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, a, webPending));
        Assert.Contains("Bekleyen acente talebi yok", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, approvals)));

        // 3) Acente oda fiyatı: eski formun breakfastPrice alanı gönderilse de odanın kahvaltı fiyatı değişmez.
        var edit = $"/Admin/Agency?id={agency.Id}&tab=fiyat";
        Assert.DoesNotContain("name=\"breakfastPrice\"", await IsolatedSaasHost.PageAsync(owner, edit));
        using (var price = await IsolatedSaasHost.PostAsync(owner, edit, "/Admin/Agency/SetRoomPrice", new()
            { ["agencyId"] = agency.Id.ToString(), ["roomId"] = a.Room.ToString(), ["price"] = "800", ["breakfastPrice"] = "999" }))
            Assert.Equal(HttpStatusCode.Redirect, price.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(800m, (await db.AgencyRoomPrices.SingleAsync()).PricePerNight);
            Assert.Equal(150m, (await db.Rooms.SingleAsync()).BreakfastPricePerPersonPerNight);
        }
    }

    // StatusAsync yardımcısı aynı partial sınıfta DashboardDailyCardHttpTests.cs içinde tanımlı.
}
