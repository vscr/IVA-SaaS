using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyPortalSearchCombinesAvailabilityStayRulesOccupancyAndNetPrice()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "portal-search-a");
        var b = await HotelAsync(host, "portal-search-b");
        await EnableAgencyAsync(host, a);
        await EnableAgencyAsync(host, b);
        await SeedAgencyAsync(host, a, "Search Agency", "0000000051", 675, false);

        int breakfastPlan;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var offered = await db.Rooms.SingleAsync();
            offered.MaxChildren = 2;
            offered.BreakfastPricePerPersonPerNight = 999;
            var plan = new RatePlan { Name = "Kahvaltılı", AdjustmentPercent = 20, BoardType = BoardType.BedAndBreakfast };
            db.RatePlans.Add(plan); await db.SaveChangesAsync(); breakfastPlan = plan.Id;

            Room RoomFor(string code, int capacity = 2, int children = 2, bool active = true) =>
                new() { RoomCode = code, Name = code, Capacity = capacity, MaxChildren = children, IsActive = active, BasePrice = 990 };
            var blocked = RoomFor("Blocked");
            var occupied = RoomFor("Occupied");
            var minStay = RoomFor("MinStay");
            var stopSell = RoomFor("StopSell");
            db.Rooms.AddRange(RoomFor("Small", 1), RoomFor("Inactive", active: false), blocked, occupied, minStay, stopSell, RoomFor("Adults", children: 0));
            await db.SaveChangesAsync();
            db.BlockedDates.Add(new() { RoomId = blocked.Id, StartDate = Day, EndDate = Day.AddDays(2) });
            db.StayRestrictions.Add(new() { RoomId = minStay.Id, StartDate = Day, EndDate = Day, MinNights = 3 });
            db.StayDayClosures.Add(new() { RoomId = stopSell.Id, Date = Day.AddDays(1), StopSell = true });
            db.Reservations.Add(new Reservation
            {
                RoomId = occupied.Id, GuestName = "Existing booking", GuestCount = 2, CheckInDate = Day, CheckOutDate = Day.AddDays(2),
                Status = ReservationStatus.Confirmed, TotalPrice = 1800
            });
            await db.SaveChangesAsync();
        }

        var search = $"/Agency/Search?checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}&guestCount=2&childCount=2";
        var validSearch = search + "&childAges=2&childAges=4";
        var cookies = new CookieContainer();
        using var portal = host.Client(a.Host, cookies);
        Assert.Equal(HttpStatusCode.Unauthorized, (await portal.GetAsync(validSearch)).StatusCode);
        await StartAgencyPortalSessionAsync(portal, "0000000051");

        var portalHtml = await IsolatedSaasHost.PageAsync(portal, "/Agency");
        Assert.Contains("data-room-card=\"result\"", portalHtml);
        Assert.Contains("data-action-label=\"Talep gönder\"", WebUtility.HtmlDecode(portalHtml));
        AssertPortalMarkupUsesExternalAssets(portalHtml);
        Assert.Equal(HttpStatusCode.BadRequest, (await portal.GetAsync(search)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await portal.GetAsync(search + "&childAges=2&childAges=99")).StatusCode);

        var found = await JsonAsync(portal, validSearch);
        Assert.Equal(2, found.GetProperty("nights").GetInt32());
        var room = Assert.Single(found.GetProperty("rooms").EnumerateArray());
        Assert.Equal(a.Room, room.GetProperty("id").GetInt32());
        Assert.Equal(1350m, room.GetProperty("total").GetDecimal());
        Assert.False(room.TryGetProperty("breakfastAvailable", out _));
        Assert.Equal(2, room.GetProperty("options").GetArrayLength());
        var quote = $"/Agency/CalculatePrice?checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}&guestCount=2&ratePlanId={breakfastPlan}";
        Assert.Equal(1620m, (await JsonAsync(portal, quote + $"&roomId={a.Room}")).GetProperty("total").GetDecimal());
        Assert.Equal(HttpStatusCode.NotFound, (await portal.GetAsync(quote + $"&roomId={b.Room}")).StatusCode);

        using var replay = host.Client(b.Host);
        foreach (var path in new[] { validSearch, "/Agency/Statement" })
        {
            using var replayRequest = new HttpRequestMessage(HttpMethod.Get, path);
            replayRequest.Headers.Add("Cookie", cookies.GetCookieHeader(new Uri(portal.BaseAddress!, "/Agency")));
            using var response = await replay.SendAsync(replayRequest);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyPortalStatementAndReservationFiltersShowOnlyOwnRowsAndLedgerAmounts()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "portal-statement-a");
        await EnableAgencyAsync(host, a);
        var own = await SeedAgencyAsync(host, a, "Own Statement Agency", "0000000052", 700, false);
        var other = await SeedAgencyAsync(host, a, "Other Statement Agency", "0000000053", 800, false);
        int confirmedId, cancelledId, pastId, pendingId, otherId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Agencies.SingleAsync(x => x.Id == own.Id)).CanCreateConfirmedReservations = true;
            Reservation Stay(int agency, string name, DateTime start, ReservationStatus status, decimal price, decimal paid) =>
                new() { AgencyId = agency, RoomId = a.Room, GuestName = name, GuestCount = 2, CheckInDate = start,
                    CheckOutDate = start.AddDays(2), Status = status, TotalPrice = price, PaidAmount = paid, Source = ReservationSources.Agency };

            var confirmed = Stay(own.Id, "Own confirmed", Day, ReservationStatus.Confirmed, 1500, 600);
            confirmed.ChildCount = 1;
            confirmed.ChildAges = "4";
            confirmed.BreakfastIncluded = true;
            var cancelled = Stay(own.Id, "Own cancelled", Day.AddDays(3), ReservationStatus.Cancelled, 1000, 250);
            var pending = Stay(own.Id, "Own pending", Day.AddDays(6), ReservationStatus.Pending, 1000, 0);
            var past = Stay(own.Id, "Own past", DateTime.Today.AddDays(-10), ReservationStatus.CheckedOut, 500, 500);
            var unrelated = Stay(other.Id, "Unrelated confirmed", Day.AddDays(9), ReservationStatus.Confirmed, 2200, 200);
            db.Reservations.AddRange(confirmed, cancelled, pending, past, unrelated);
            await db.SaveChangesAsync();
            db.PaymentEntries.AddRange(
                new PaymentEntry { ReservationId = confirmed.Id, Date = Day.AddDays(-2), Amount = 600, Kind = PaymentEntryKind.Collection },
                new PaymentEntry { ReservationId = cancelled.Id, Date = Day.AddDays(-3), Amount = 400, Kind = PaymentEntryKind.Collection },
                new PaymentEntry { ReservationId = cancelled.Id, Date = Day.AddDays(-1), Amount = -150, Kind = PaymentEntryKind.Refund });
            await db.SaveChangesAsync();
            (confirmedId, cancelledId, pendingId, pastId, otherId) = (confirmed.Id, cancelled.Id, pending.Id, past.Id, unrelated.Id);
        }

        using var portal = host.Client(a.Host);
        using (var unauthenticated = await portal.GetAsync("/Agency/Statement")) AssertAgencyLogin(unauthenticated);
        await StartAgencyPortalSessionAsync(portal, "0000000052");

        var searchHtml = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency"));
        Assert.Contains("data-action-label=\"Rezervasyon yap\"", searchHtml);
        var upcoming = await IsolatedSaasHost.PageAsync(portal, "/Agency?tab=reservations");
        Assert.Contains($"data-reservation-id=\"{confirmedId}\"", upcoming);
        Assert.Contains($"data-reservation-id=\"{pendingId}\"", upcoming);
        Assert.Contains($"/Agency/Update/{confirmedId}", upcoming);
        Assert.Contains("2 yetişkin · 1 çocuk", WebUtility.HtmlDecode(upcoming));
        Assert.Contains("Kahvaltı dahil (eski kayıt)", WebUtility.HtmlDecode(upcoming));
        Assert.DoesNotContain($"data-reservation-id=\"{otherId}\"", upcoming);
        Assert.DoesNotContain($"data-reservation-id=\"{cancelledId}\"", upcoming);
        var pastHtml = await IsolatedSaasHost.PageAsync(portal, "/Agency?tab=reservations&filter=past");
        Assert.Contains($"data-reservation-id=\"{pastId}\"", pastHtml);
        Assert.DoesNotContain($"/Agency/Update/{pastId}", pastHtml);
        var cancelledHtml = await IsolatedSaasHost.PageAsync(portal, "/Agency?tab=reservations&filter=cancelled");
        Assert.Contains($"data-reservation-id=\"{cancelledId}\"", cancelledHtml);
        Assert.DoesNotContain($"/Agency/Cancel/{cancelledId}", cancelledHtml);
        AssertPortalMarkupUsesExternalAssets(upcoming);

        var period = $"from={Day:yyyy-MM-dd}&to={Day.AddDays(10):yyyy-MM-dd}";
        var statementRaw = await IsolatedSaasHost.PageAsync(portal, $"/Agency/Statement?{period}&agencyId={other.Id}");
        var statement = WebUtility.HtmlDecode(statementRaw);
        Assert.Contains("data-statement-total>₺1.750,00", statement);
        Assert.Contains("data-statement-paid>₺850,00", statement);
        Assert.Contains("data-statement-remaining>₺900,00", statement);
        Assert.Contains($"{Day.AddDays(-1):dd.MM.yyyy}</time> · İade · ₺-150,00", statement);
        foreach (var id in new[] { confirmedId, cancelledId })
            Assert.Contains($"data-statement-reservation=\"{id}\"", statement);
        foreach (var id in new[] { pendingId, pastId, otherId })
            Assert.DoesNotContain($"data-statement-reservation=\"{id}\"", statement);
        AssertPortalMarkupUsesExternalAssets(statementRaw);
        using var invalid = await portal.GetAsync($"/Agency/Statement?from={Day.AddDays(3):yyyy-MM-dd}&to={Day:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        Assert.Equal("/Agency/Statement", invalid.Headers.Location?.OriginalString);
    }

    private static async Task StartAgencyPortalSessionAsync(HttpClient portal, string phone)
    {
        using var login = await IsolatedSaasHost.PostAsync(portal, "/Agency/Login", "/Agency/Login",
            new() { ["phone"] = phone, ["password"] = IsolatedSaasHost.Password });
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
    }

    private static void AssertPortalMarkupUsesExternalAssets(string html)
    {
        Assert.DoesNotMatch(@"(?i)<script\b(?![^>]*\bsrc=)", html);
        Assert.DoesNotMatch("(?i)\\s(?:style|onclick|onchange)=\"", html);
        foreach (Match match in Regex.Matches(html, "<style\\b[^>]*>", RegexOptions.IgnoreCase))
            Assert.Contains("id=\"iva-theme\"", match.Value);
    }
}
