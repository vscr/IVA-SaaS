using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 16.11.2026: takvimdeki "Günlük Konaklama Durumu" bölümü kaldırıldı; hızlı işlemleri Bugün sayfasındaki tek günlük durum
// kartında. Bugün sayfasındaki Raporlar sekmesi kaldırıldı (eski adres Bugün'de açılır). Gerçek HTTP hattı, sentetik otel;
// misafirde e-posta yok (bildirim gitmez), KBS ayarlı değil.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task DashboardDailyCardMovesCalendarActionsAndDropsReportsTab()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "daily-card");
        var today = TenantTimeZone.NowIn("Europe/Istanbul").Date;
        string Day(DateTime d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        int arrival, departure, inHouse;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var r102 = new Room { Name = "Oda 102", RoomCode = "102", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            var r103 = new Room { Name = "Oda 103", RoomCode = "103", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            db.Rooms.AddRange(r102, r103, new Room { Name = "Oda 104", RoomCode = "104", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 });
            await db.SaveChangesAsync();
            Reservation Booking(int room, DateTime from, DateTime to, ReservationStatus status, decimal paid, string name, string? phone) => new()
            {
                RoomId = room, CheckInDate = from, CheckOutDate = to, GuestName = name, GuestPhone = phone, GuestCount = 2,
                Status = status, Currency = "TL", TotalPrice = 2000, PaidAmount = paid, PaymentMethod = PaymentMethods.Cash,
                Source = ReservationSources.Direct
            };
            var arriving = Booking(a.Room, today, today.AddDays(2), ReservationStatus.Confirmed, 2000, "Gelen Misafir", "0532 123 45 67");
            var leaving = Booking(r102.Id, today.AddDays(-2), today, ReservationStatus.CheckedIn, 500, "Çıkan Misafir", null);
            var staying = Booking(r103.Id, today.AddDays(-1), today.AddDays(1), ReservationStatus.CheckedIn, 2000, "Kalan Misafir", "+90 555 000 11 22");
            db.Reservations.AddRange(arriving, leaving, staying);
            await db.SaveChangesAsync();
            (arrival, departure, inHouse) = (arriving.Id, leaving.Id, staying.Id);
        }

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);

        // Takvimde bölüm ve veri uç noktası yok.
        var calendar = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"));
        Assert.DoesNotContain("Günlük Konaklama Durumu", calendar);
        Assert.DoesNotContain("todayPanel", calendar);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync("/Admin/Calendar/TodayStatus")).StatusCode);

        // Bugün: tek kart, sayılar ve gruplar; eski giriş/çıkış kutuları yok.
        var dashboard = await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard");
        var card = DailyCard(dashboard);
        Assert.DoesNotContain("today-filters", dashboard);
        Assert.Equal(5, Regex.Matches(card, "role=\"button\" href=\"/Admin/Dashboard").Count);
        Assert.Contains("Bu gece", WebUtility.HtmlDecode(card));
        Assert.Contains("Konaklayanlar", WebUtility.HtmlDecode(card), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("f=arrivals", card);
        Assert.Contains("f=departures", card);
        Assert.Contains("f=inhouse", card);
        Assert.Contains("__RequestVerificationToken", card);

        // Yönetici: giriş (bugün), çıkış (son gece = dün), WhatsApp, tahsilat. Konaklayan (giriş yapmış) için giriş yok.
        var arrivalRow = Row(card, arrival);
        Assert.Contains("data-today-intent=\"status\"", arrivalRow);
        Assert.DoesNotContain("wa.me", arrivalRow);
        var arrivalActions = await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/TodayActions/{arrival}");
        Assert.Contains("href=\"https://wa.me/905321234567\"", arrivalActions);
        Assert.Contains("name=\"newStatus\" value=\"2\"", arrivalActions);
        Assert.DoesNotContain("paymentLedger", arrivalRow);   // ödenmiş
        var departureRow = Row(card, departure);
        Assert.Contains("data-today-intent=\"status\"", departureRow);
        Assert.DoesNotContain("wa.me", departureRow);         // telefon yok
        Assert.Contains($"data-today-open=\"{departure}\"", departureRow);
        var stayRow = Row(card, inHouse);
        Assert.DoesNotContain("data-daily-status", stayRow);
        Assert.DoesNotContain("wa.me", stayRow);
        Assert.Contains("href=\"https://wa.me/905550001122\"", await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/TodayActions/{inHouse}"));

        // Raporlar sekmesi yok; eski adres Bugün'de açılır, Takvim sekmesi kalır.
        foreach (var address in new[] { "/Admin/Dashboard", "/Admin/Dashboard?tab=reports" })
        {
            var page = await IsolatedSaasHost.PageAsync(owner, address);
            Assert.DoesNotContain("id=\"tab-reports\"", page);
            Assert.DoesNotContain("pane-reports", page);
            Assert.DoesNotContain("data-hash=\"raporlar\"", page);
            Assert.Contains("id=\"tab-calendar\"", page);
            Assert.Contains("id=\"dashDaily\"", page);
        }

        // Kartın uç noktası: takvimdekiyle aynı kurallar (bugün → giriş).
        using (var done = await IsolatedSaasHost.PostAsync(owner, "/Admin/Dashboard", "/Admin/Calendar/UpdateDailyStatus",
                   new() { ["id"] = arrival.ToString(CultureInfo.InvariantCulture), ["newStatus"] = "2", ["date"] = Day(today) }))
            await AssertSuccessAsync(done, true);
        Assert.Equal(ReservationStatus.CheckedIn, await StatusAsync(host, a, arrival));
        Assert.DoesNotContain("data-daily-status", Row(DailyCard(await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard")), arrival));

        // Ön büro: giriş/çıkış ve WhatsApp görünür, "Tahsilat al" görünmez; çıkış dünkü gece üzerinden yapılır.
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        var staffCard = DailyCard(await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard"));
        Assert.DoesNotContain("paymentLedger", staffCard);
        Assert.DoesNotContain("wa.me", staffCard);
        Assert.DoesNotContain("Tahsilat al", WebUtility.HtmlDecode(staffCard));
        Assert.Contains("data-today-intent=\"status\"", Row(staffCard, departure));
        using (var done = await IsolatedSaasHost.PostAsync(owner, "/Admin/Dashboard", "/Admin/Calendar/UpdateDailyStatus",
                   new() { ["id"] = departure.ToString(CultureInfo.InvariantCulture), ["newStatus"] = "3", ["date"] = Day(today.AddDays(-1)) }))
            await AssertSuccessAsync(done, true);
        Assert.Equal(ReservationStatus.CheckedOut, await StatusAsync(host, a, departure));
        Assert.DoesNotContain("data-status=\"3\"", Row(DailyCard(await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard")), departure));
    }

    private static string DailyCard(string html)
    {
        var match = Regex.Match(html, "<section class=\"dash-card dash-daily\" id=\"dashDaily\".*?<!-- Son rezervasyonlar -->", RegexOptions.Singleline);
        Assert.True(match.Success, "Günlük durum kartı yok.");
        return match.Value;
    }

    private static string Row(string card, int id)
    {
        var match = Regex.Match(card, $"<li class=\"dash-daily-row\" data-daily-row=\"{id}\"[^>]*>.*?</li>", RegexOptions.Singleline);
        Assert.True(match.Success, $"Kartta {id} numaralı satır yok.");
        return match.Value;
    }

    private static async Task<ReservationStatus> StatusAsync(IsolatedSaasHost host, Hotel hotel, int id)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        return (await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.AsNoTracking().SingleAsync(r => r.Id == id)).Status;
    }
}
