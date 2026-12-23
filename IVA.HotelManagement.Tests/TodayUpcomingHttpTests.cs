using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 21.11.2026 Bugün ekranı "Yaklaşan" kutusu: girişi yarın ya da sonra olan Onaylı/Bekleyen en yakın 10 kayıt (giriş tarihi,
// sonra kayıt anı). Bugünkü giriş, iptal ve Gelmedi listede yok; başka otelin kaydı görünmez; ön büro tutar görmez.
// Gerçek HTTP hattı, sentetik oteller, yerel PostgreSQL (IVA_RUN_SQL_TESTS=1).
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task TodayUpcomingListsNearestTenFutureArrivalsForThisHotelOnly()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "upcoming-a");
        var b = await HotelAsync(host, "upcoming-b");
        var empty = await HotelAsync(host, "upcoming-empty");
        var today = TenantTimeZone.NowIn("Europe/Istanbul").Date;
        var tr = new CultureInfo("tr-TR");
        int todayArrival, cancelled, noShow, pending, earlyCreated, lateCreated;
        var later = new List<int>();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rooms = Enumerable.Range(102, 14).Select(n => new Room { Name = "Oda " + n, RoomCode = n.ToString(CultureInfo.InvariantCulture),
                IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 }).ToList();
            db.Rooms.AddRange(rooms);
            await db.SaveChangesAsync();
            Reservation Stay(int room, int from, int nights, ReservationStatus status, string name) => new()
            {
                RoomId = room, CheckInDate = today.AddDays(from), CheckOutDate = today.AddDays(from + nights), Status = status,
                GuestName = name, GuestPhone = "0532 123 45 67", GuestCount = 2, TotalPrice = 1500, PaidAmount = 500,
                Currency = "TL", PaymentMethod = PaymentMethods.Cash, Source = ReservationSources.Direct
            };
            var arriving = Stay(a.Room, 0, 2, ReservationStatus.Confirmed, "Bugün Gelen");
            var cancel = Stay(rooms[0].Id, 1, 2, ReservationStatus.Cancelled, "İptal Misafir");
            var absent = Stay(rooms[1].Id, 1, 2, ReservationStatus.NoShow, "Gelmeyen Misafir");
            var waiting = Stay(rooms[2].Id, 2, 2, ReservationStatus.Pending, "Bekleyen Misafir");
            // Same arrival day: the one created earlier comes first, although it has the larger id.
            var second = Stay(rooms[3].Id, 3, 2, ReservationStatus.Confirmed, "Sonra Kayıt");
            var first = Stay(rooms[4].Id, 3, 2, ReservationStatus.Confirmed, "Önce Kayıt");
            db.Reservations.AddRange(arriving, cancel, absent, waiting);
            await db.SaveChangesAsync();
            db.Reservations.Add(second); await db.SaveChangesAsync();
            db.Reservations.Add(first); await db.SaveChangesAsync();
            // Nine more future stays (4..12 days ahead): only the first seven fit into the ten-row list.
            var rest = Enumerable.Range(0, 9).Select(i => Stay(rooms[5 + i].Id, 4 + i, 1, ReservationStatus.Confirmed, "Sıradaki " + (i + 1))).ToList();
            db.Reservations.AddRange(rest);
            await db.SaveChangesAsync();
            await db.Reservations.Where(r => r.Id == second.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-1)));
            await db.Reservations.Where(r => r.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-3)));
            (todayArrival, cancelled, noShow, pending, earlyCreated, lateCreated) = (arriving.Id, cancel.Id, absent.Id, waiting.Id, first.Id, second.Id);
            later.AddRange(rest.Select(r => r.Id));
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Reservations.Add(new Reservation
            {
                RoomId = b.Room, CheckInDate = today.AddDays(1), CheckOutDate = today.AddDays(2), Status = ReservationStatus.Confirmed,
                GuestName = "Başka Otel Misafiri", GuestCount = 2, TotalPrice = 1000, Currency = "TL",
                PaymentMethod = PaymentMethods.Cash, Source = ReservationSources.Direct
            });
            await db.SaveChangesAsync();
        }
        var expected = new[] { pending, earlyCreated, lateCreated }.Concat(later.Take(7)).ToList();
        Assert.Equal(DashboardService.UpcomingListSize, expected.Count);

        // Service: one bounded list, this hotel only.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var dto = await scope.ServiceProvider.GetRequiredService<IDashboardService>().GetDashboardDataAsync();
            Assert.Equal(expected, dto.Upcoming.Select(r => r.Id).ToList());
            Assert.Contains(dto.Arrivals, r => r.Id == todayArrival);
            Assert.True(dto.Upcoming.Zip(dto.Upcoming.Skip(1)).All(p => p.First.CheckInDate <= p.Second.CheckInDate));
            Assert.Equal(1000m, dto.Upcoming.Single(r => r.Id == pending).Balance);
        }

        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var page = await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard?tab=today&f=upcoming");
        var card = DailyCard(page);
        Assert.Equal(5, Regex.Matches(card, "role=\"button\" href=\"/Admin/Dashboard").Count);
        var tile = Regex.Match(card, "<a role=\"button\" href=\"/Admin/Dashboard\\?tab=today&(amp;)?f=upcoming\" aria-pressed=\"true\">.*?</a>", RegexOptions.Singleline);
        Assert.True(tile.Success, "Yaklaşan kutusu seçili değil.");
        var tileText = WebUtility.HtmlDecode(tile.Value);
        Assert.Contains("<strong>10</strong>", tileText);
        Assert.Contains("Yaklaşan", tileText);
        Assert.Contains("en yakın " + today.AddDays(2).ToString("d MMM", tr), tileText);

        var list = UpcomingSection(card);
        Assert.DoesNotContain("hidden", Regex.Match(list, "<section[^>]*>").Value);
        var text = WebUtility.HtmlDecode(list);
        Assert.Contains("Yaklaşan girişler", text);
        Assert.Contains("10 rezervasyon", text);
        Assert.Equal(expected, Regex.Matches(list, "data-daily-row=\"(\\d+)\"").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList());
        foreach (var excluded in new[] { todayArrival, cancelled, noShow, later[7], later[8] })
            Assert.DoesNotContain($"data-daily-row=\"{excluded}\"", list);
        Assert.DoesNotContain("Başka Otel Misafiri", WebUtility.HtmlDecode(page));
        Assert.Contains("Onay bekliyor", text);
        Assert.Contains("Onaylı", text);
        Assert.Contains("Kalan ₺1.000,00", text);
        Assert.DoesNotContain("Giriş yap", text);
        Assert.DoesNotContain("data-today-intent=\"status\"", list);
        var row = WebUtility.HtmlDecode(Row(list, earlyCreated));
        Assert.Contains($"id=\"res-{earlyCreated}\"", row);
        Assert.Contains($"returnUrl=%2FAdmin%2FDashboard%3Ftab%3Dtoday%26f%3Dupcoming%23res-{earlyCreated}", row);
        Assert.Contains(">Detayı aç</a>", row);
        Assert.Contains("data-today-intent=\"menu\"", row);
        Assert.Contains($"data-return-url=\"/Admin/Dashboard?tab=today&f=upcoming#res-{earlyCreated}\"", row);
        var (from, to) = (today.AddDays(3), today.AddDays(5));
        var dates = from.ToString(from.Year == to.Year && from.Month == to.Month ? "%d" : "d MMM", tr) + " → " + to.ToString("d MMM", tr);
        Assert.Contains(dates + " · 2 gece · 2 kişi", row);

        // ⋮ panel for a future stay: no check-in, but contact/detail stay available.
        var actions = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner,
            $"/Admin/ReservationManagement/TodayActions/{earlyCreated}?returnUrl={Uri.EscapeDataString($"/Admin/Dashboard?tab=today&f=upcoming#res-{earlyCreated}")}"));
        Assert.DoesNotContain("Giriş yap", actions);
        Assert.Contains("Detayı aç", actions);

        // Staff: same rows, no amounts.
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        var staffList = UpcomingSection(DailyCard(await IsolatedSaasHost.PageAsync(owner, "/Admin/Dashboard?tab=today&f=upcoming")));
        Assert.Equal(expected, Regex.Matches(staffList, "data-daily-row=\"(\\d+)\"").Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToList());
        Assert.DoesNotContain("today-balance", staffList);
        Assert.DoesNotContain("₺", WebUtility.HtmlDecode(staffList));

        // Empty hotel: tile says "yok" and the list shows its own empty text.
        using var other = host.Client(empty.Host);
        await IsolatedSaasHost.LoginAsync(other, empty.Email);
        var emptyCard = DailyCard(await IsolatedSaasHost.PageAsync(other, "/Admin/Dashboard?tab=today&f=upcoming"));
        var emptyTile = WebUtility.HtmlDecode(Regex.Match(emptyCard, "<a role=\"button\" href=\"/Admin/Dashboard\\?tab=today&(amp;)?f=upcoming\".*?</a>", RegexOptions.Singleline).Value);
        Assert.Contains("<strong>0</strong>", emptyTile);
        Assert.Contains("yok", emptyTile);
        Assert.Contains("Yaklaşan rezervasyon yok.", WebUtility.HtmlDecode(UpcomingSection(emptyCard)));
    }

    private static string UpcomingSection(string card)
    {
        var match = Regex.Match(card, "<section class=\"dash-daily-group[^\"]*\" id=\"dashDaily-upcoming\".*?</section>", RegexOptions.Singleline);
        Assert.True(match.Success, "Yaklaşan listesi yok.");
        return match.Value;
    }
}
