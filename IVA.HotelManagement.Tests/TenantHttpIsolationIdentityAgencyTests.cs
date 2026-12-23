using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyIdentityMembershipCannotBecomeAnAdministratorOrAPhonePortalSession()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "identity-agency-a");
        var b = await HotelAsync(host, "identity-agency-b");
        await EnableAgencyAsync(host, a);
        await MembershipAsync(host, a, TenantRole.Agency, true);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TenantMemberships.Add(new() { TenantId = b.Id, UserId = a.OwnerId, Role = TenantRole.Agency });
            await db.SaveChangesAsync();
        }
        var cookies = new CookieContainer();
        using var ca = host.Client(a.Host, cookies);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        foreach (var path in new[] { "/Admin/Dashboard", "/Admin/RoomManagement", "/Admin/ReservationManagement" })
        {
            using var denied = await ca.GetAsync(path);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync("/Platform")).StatusCode);
        using (var portal = await ca.GetAsync("/Agency")) AssertAgencyLogin(portal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ca.GetAsync($"/Agency/RoomDetail/{a.Room}")).StatusCode);
        using (var copied = new HttpRequestMessage(HttpMethod.Get, "/Admin/ChangePassword"))
        {
            copied.Headers.Add("Cookie", cookies.GetCookieHeader(ca.BaseAddress!));
            using var rejected = await cb.SendAsync(copied);
            AssertLoginChallenge(rejected);
        }
        await IsolatedSaasHost.LoginAsync(cb, a.Email);
        using (var denied = await cb.GetAsync("/Admin/Dashboard"))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using var ownerB = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ownerB, b.Email);
        await IsolatedSaasHost.PageAsync(ownerB, "/Admin/Dashboard");
        await EvidenceAsync("agency-identity", new { tenants = 2, agencyRoleCannotAdministerHotel = true,
            identityDoesNotGrantPhonePortalSession = true, multiMembershipCookieReplayRejected = true,
            independentOwnerStillAuthorized = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PhonePortalSessionsAndReservationMutationsStayWithinTheirHotelAndAgency()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "phone-agency-a");
        var b = await HotelAsync(host, "phone-agency-b");
        await EnableAgencyAsync(host, a);
        await EnableAgencyAsync(host, b);
        var aa = await SeedAgencyAsync(host, a, "Synthetic Agency A", "0000000001", 700, false);
        var ab = await SeedAgencyAsync(host, a, "Synthetic Other Agency A", "0000000002", 900, true);
        var ba = await SeedAgencyAsync(host, b, "Synthetic Agency B", "0000000001", 1100, true);
        var cookies = new CookieContainer();
        using var ca = host.Client(a.Host, cookies);
        using var cb = host.Client(b.Host);
        foreach (var client in new[] { ca, cb })
        {
            using var login = await IsolatedSaasHost.PostAsync(client, "/Agency/Login", "/Agency/Login", new() { ["phone"] = "0000000001", ["password"] = IsolatedSaasHost.Password });
            Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
            Assert.Equal("/Agency/Index", login.Headers.Location!.OriginalString);
        }
        var pageA = await IsolatedSaasHost.PageAsync(ca, "/Agency");
        var pageB = await IsolatedSaasHost.PageAsync(cb, "/Agency");
        Assert.Contains("Synthetic Agency A", pageA);
        Assert.DoesNotContain("Synthetic Agency B", pageA);
        Assert.DoesNotContain("Synthetic Protected Guest", pageA);
        Assert.Contains("Synthetic Agency B", pageB);
        Assert.DoesNotContain("Synthetic Agency A", pageB);
        Assert.Contains(".HotelManagement.AgencyAuth=", cookies.GetCookieHeader(new Uri(ca.BaseAddress!, "/Agency")));
        using var replay = host.Client(b.Host);
        foreach (var path in new[] { "/Agency", $"/Agency/RoomDetail/{b.Room}", $"/Agency/CalendarData?roomId={b.Room}&year={Day.Year}&month={Day.Month}" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Cookie", cookies.GetCookieHeader(new Uri(ca.BaseAddress!, "/Agency")));
            using var result = await replay.SendAsync(request);
            if (path == "/Agency") AssertAgencyLogin(result);
            else Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await ca.GetAsync($"/Agency/RoomDetail/{b.Room}")).StatusCode);
        var calendar = await JsonAsync(ca, $"/Agency/CalendarData?roomId={b.Room}&year={Day.Year}&month={Day.Month}");
        Assert.Equal("", calendar.GetProperty("roomName").GetString());
        Assert.Empty(calendar.GetProperty("days").EnumerateArray());
        var ownDetail = await JsonAsync(ca, $"/Agency/RoomDetail/{a.Room}");
        Assert.Equal(a.Room, ownDetail.GetProperty("id").GetInt32());

        var before = await AgencyFinancialDigestAsync(host);
        using (var noCsrf = await ca.PostAsync("/Agency/Reserve", new FormUrlEncodedContent(AgencyForm(a.Room))))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        Assert.Equal(before, await AgencyFinancialDigestAsync(host));
        using (var created = await IsolatedSaasHost.PostAsync(ca, "/Agency", "/Agency/Reserve", AgencyForm(a.Room)))
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        int ownId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var own = await db.Reservations.IgnoreQueryFilters().SingleAsync(r => r.TenantId == a.Id && r.AgencyId == aa.Id);
            ownId = own.Id;
            Assert.Equal(a.Room, own.RoomId);
            Assert.Equal(1400m, own.TotalPrice);
            Assert.Equal(0m, own.PaidAmount);
            Assert.Equal(ReservationStatus.Pending, own.Status);
        }
        before = await AgencyFinancialDigestAsync(host);
        // HTTP redirects alone are not a rejection oracle: reconcile persisted rows and all payment amounts.
        using (var foreignRoom = await IsolatedSaasHost.PostAsync(ca, "/Agency", "/Agency/Reserve", AgencyForm(b.Room)))
            Assert.Equal(HttpStatusCode.Redirect, foreignRoom.StatusCode);
        foreach (var id in new[] { ab.Reservation, ba.Reservation })
        {
            using var cancel = await IsolatedSaasHost.PostAsync(ca, "/Agency", $"/Agency/Cancel/{id}", new());
            Assert.Equal(HttpStatusCode.Redirect, cancel.StatusCode);
            using var update = await IsolatedSaasHost.PostAsync(ca, "/Agency", $"/Agency/Update/{id}", AgencyForm(a.Room));
            Assert.Equal(HttpStatusCode.Redirect, update.StatusCode);
        }
        using (var foreignRoomUpdate = await IsolatedSaasHost.PostAsync(ca, "/Agency", $"/Agency/Update/{ownId}", AgencyForm(b.Room)))
            Assert.Equal(HttpStatusCode.Redirect, foreignRoomUpdate.StatusCode);
        Assert.Equal(before, await AgencyFinancialDigestAsync(host));

        var updatedForm = AgencyForm(a.Room);
        updatedForm["CheckOutDate"] = Day.AddDays(3).ToString("yyyy-MM-dd");
        using (var updated = await IsolatedSaasHost.PostAsync(ca, "/Agency", $"/Agency/Update/{ownId}", updatedForm))
            Assert.Equal(HttpStatusCode.Redirect, updated.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var own = await db.Reservations.IgnoreQueryFilters().SingleAsync(r => r.Id == ownId);
            Assert.Equal(Day.AddDays(3), own.CheckOutDate);
            Assert.Equal(2100m, own.TotalPrice);
            Assert.Equal(ReservationStatus.Pending, own.Status);
        }
        using (var cancelled = await IsolatedSaasHost.PostAsync(ca, "/Agency", $"/Agency/Cancel/{ownId}", new()))
            Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = await db.Reservations.IgnoreQueryFilters().OrderBy(r => r.Id).ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.Equal(ReservationStatus.Cancelled, rows.Single(r => r.Id == ownId).Status);
            foreach (var id in new[] { ab.Reservation, ba.Reservation })
            {
                var row = rows.Single(r => r.Id == id);
                Assert.Equal(ReservationStatus.Pending, row.Status);
                Assert.Equal(Day.AddDays(10), row.CheckInDate);
                Assert.Equal(2200m, row.TotalPrice);
                Assert.Equal(0m, row.PaidAmount);
                Assert.Equal("Synthetic Protected Guest", row.GuestName);
            }
            Assert.Empty(await db.Payments.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
        }
        using (var loggedOut = await IsolatedSaasHost.PostAsync(ca, "/Agency", "/Agency/Logout", new())) AssertAgencyLogin(loggedOut);
        using (var exited = await ca.GetAsync("/Agency")) AssertAgencyLogin(exited);
        await IsolatedSaasHost.PageAsync(cb, "/Agency");
        await EvidenceAsync("agency-portal", new { tenants = 2, samePhoneResolvesPerTenant = true,
            copiedPortalSessionRejected = true, foreignRoomAndCalendarDenied = true, csrfRequired = true,
            foreignTenantAndOtherAgencyMutationsRejected = true, ownCreateUpdateCancelReconciled = true,
            protectedReservations = 2, paymentEntries = 0, otherTenantSessionSurvivesLogout = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PasswordChangeRefreshesCurrentCookieAndRevokesOldCookiesAcrossMemberships()
    {
        // Use production's default Identity interval; tenant validation must revoke immediately.
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "stamp-a");
        var b = await HotelAsync(host, "stamp-b");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.TenantMemberships.Add(new() { TenantId = b.Id, UserId = a.OwnerId, Role = TenantRole.Administrator });
            await db.SaveChangesAsync();
        }
        var jarA = new CookieContainer();
        var jarB = new CookieContainer();
        using var ca = host.Client(a.Host, jarA);
        using var cb = host.Client(b.Host, jarB);
        using var independent = host.Client(b.Host);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, a.Email);
        await IsolatedSaasHost.LoginAsync(independent, b.Email);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        await IsolatedSaasHost.PageAsync(ca, "/Admin/Dashboard");
        await IsolatedSaasHost.PageAsync(cb, "/Admin/Dashboard");
        var oldA = jarA.GetCookieHeader(ca.BaseAddress!);
        var oldB = jarB.GetCookieHeader(cb.BaseAddress!);
        string originalStamp;
        string independentStamp;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            originalStamp = (await users.FindByIdAsync(a.OwnerId))!.SecurityStamp!;
            independentStamp = (await users.FindByIdAsync(b.OwnerId))!.SecurityStamp!;
        }
        const string newPassword = "ChangedSynthetic456!";
        using (var changed = await IsolatedSaasHost.PostAsync(ca, "/Admin/ChangePassword", "/Admin/ChangePassword",
            new() { ["currentPassword"] = IsolatedSaasHost.Password, ["newPassword"] = newPassword, ["confirmPassword"] = newPassword }))
            Assert.Equal(HttpStatusCode.Redirect, changed.StatusCode);
        await IsolatedSaasHost.PageAsync(ca, "/Admin/Dashboard"); // Current session is explicitly refreshed.
        foreach (var (hotel, cookie) in new[] { (a, oldA), (b, oldB) })
        {
            using var replay = host.Client(hotel.Host);
            using var request = new HttpRequestMessage(HttpMethod.Get, "/Admin/Dashboard");
            request.Headers.Add("Cookie", cookie);
            using var rejected = await replay.SendAsync(request);
            AssertLoginChallenge(rejected);
        }
        await IsolatedSaasHost.PageAsync(independent, "/Admin/Dashboard");
        await IsolatedSaasHost.PageAsync(platform, "/Platform");
        using var freshB = host.Client(b.Host);
        using (var wrong = await IsolatedSaasHost.PostAsync(freshB, "/Admin/Login", "/Admin/Login",
            new() { ["Email"] = a.Email, ["Password"] = IsolatedSaasHost.Password }))
            Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        using (var correct = await IsolatedSaasHost.PostAsync(freshB, "/Admin/Login", "/Admin/Login",
            new() { ["Email"] = a.Email, ["Password"] = newPassword }))
            Assert.Equal(HttpStatusCode.Redirect, correct.StatusCode);
        await IsolatedSaasHost.PageAsync(freshB, $"/Admin/RoomManagement/Edit/{b.Room}");
        Assert.Equal(HttpStatusCode.NotFound, (await freshB.GetAsync("/Admin/Personnel")).StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.NotEqual(originalStamp, (await users.FindByIdAsync(a.OwnerId))!.SecurityStamp);
            Assert.Equal(independentStamp, (await users.FindByIdAsync(b.OwnerId))!.SecurityStamp);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var memberships = await db.TenantMemberships.Where(m => m.UserId == a.OwnerId).ToListAsync();
            Assert.Equal(2, memberships.Count);
            Assert.All(memberships, m => Assert.True(m.IsActive));
            Assert.Equal(TenantRole.Owner, memberships.Single(m => m.TenantId == a.Id).Role);
            Assert.Equal(TenantRole.Administrator, memberships.Single(m => m.TenantId == b.Id).Role);
            Assert.Empty(await db.Reservations.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
        }
        await EvidenceAsync("security-stamp", new { tenants = 2, passwordChangedViaHttp = true,
            currentCookieRefreshed = true, bothPreviousTenantCookiesRevoked = true, oldPasswordRejected = true,
            newPasswordAndMembershipRolesWork = true, unrelatedOwnerAndPlatformSessionsPreserved = true,
            validationIntervalForcedToZeroInTestOnly = true });
    }

    private static void AssertAgencyLogin(HttpResponseMessage response)
    { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Equal("/Agency/Login", response.Headers.Location!.OriginalString); }

    private static Dictionary<string, string> AgencyForm(int room) => new()
    {
        ["RoomId"] = room.ToString(), ["CheckInDate"] = Day.ToString("yyyy-MM-dd"),
        ["CheckOutDate"] = Day.AddDays(2).ToString("yyyy-MM-dd"), ["GuestName"] = "Synthetic Agency Guest",
        ["GuestCount"] = "2", ["ChildCount"] = "0", ["BreakfastIncluded"] = "false"
    };

    private static async Task EnableAgencyAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Acceptance", new[] { ModuleKeys.Agency });
    }

    private static async Task<(int Id, int Reservation)> SeedAgencyAsync(IsolatedSaasHost host, Hotel hotel,
        string name, string phone, decimal price, bool reservation)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var agency = new Agency { Name = name };
        agency.Users.Add(new AgencyUser { Name = "Synthetic Agent", Phone = phone });
        agency.RoomPrices.Add(new AgencyRoomPrice { RoomId = hotel.Room, PricePerNight = price });
        var agent = agency.Users.Single(); agent.PasswordHash = new PasswordHasher<AgencyUser>().HashPassword(agent, IsolatedSaasHost.Password);
        db.Agencies.Add(agency);
        await db.SaveChangesAsync();
        if (!reservation) return (agency.Id, 0);
        var row = new Reservation { AgencyId = agency.Id, RoomId = hotel.Room, GuestName = "Synthetic Protected Guest",
            GuestCount = 2, CheckInDate = Day.AddDays(10), CheckOutDate = Day.AddDays(12), TotalPrice = 2200,
            Status = ReservationStatus.Pending, Source = ReservationSources.Agency };
        db.Reservations.Add(row);
        await db.SaveChangesAsync();
        return (agency.Id, row.Id);
    }

    private static async Task<string> AgencyFinancialDigestAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.Reservations.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.AgencyId, r.RoomId, r.GuestName, r.GuestCount, r.CheckInDate,
                r.CheckOutDate, r.Status, r.TotalPrice, r.PaidAmount, r.Currency, r.Notes, r.UpdatedAt }).ToListAsync();
        var payments = await db.Payments.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.TenantId, p.Status, p.Amount }).ToListAsync();
        var entries = await db.PaymentEntries.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.TenantId, p.Amount }).ToListAsync();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { rows, payments, entries }))));
    }
}
