using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyRulesStaleCancellationRollsBackNotificationAndKeepsHotelState()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-cancel-conflict");
        await EnableAgencyAsync(host, a);
        var agency = await SeedAgencyAsync(host, a, "Rules", "0000000072", 700, true);
        await using var stale = host.Services.CreateAsyncScope();
        await stale.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
        var db = stale.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Reservations.SingleAsync();
        await using (var changed = host.Services.CreateAsyncScope())
        {
            await changed.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var other = changed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await other.Reservations.SingleAsync()).Status = ReservationStatus.CheckedIn;
            await other.SaveChangesAsync();
        }
        var result = await stale.ServiceProvider.GetRequiredService<IAgencyService>().CancelReservationAsync(agency.Id, agency.Reservation);
        Assert.False(result.Success);
        Assert.Empty(db.ChangeTracker.Entries<NotificationOutbox>().Where(e => e.State == EntityState.Added));
        // A subsequent save in the same scope cannot publish a rolled-back event.
        await db.SaveChangesAsync();
        Assert.Equal(ReservationStatus.CheckedIn, (await db.Reservations.SingleAsync()).Status);
        Assert.Empty(await db.NotificationOutbox.ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyRulesTimeoutSettingExpiryCancellationOutboxAndInactiveEndpointsStayTenantScoped()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-rules-a");
        var b = await HotelAsync(host, "agency-rules-b");
        await EnableAgencyAsync(host, a);
        await EnableAgencyAsync(host, b);
        var own = await SeedAgencyAsync(host, a, "Rules A", "0000000071", 700, true);
        var foreign = await SeedAgencyAsync(host, b, "Rules B", "0000000071", 800, true);
        using var portal = host.Client(a.Host);
        using var otherPortal = host.Client(b.Host);
        await StartAgencyPortalSessionAsync(portal, "0000000071");
        await StartAgencyPortalSessionAsync(otherPortal, "0000000071");
        Assert.Contains("Otel 24 saat içinde onaylamazsa talep düşer.", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        const string page = "/Admin/PaymentMethods";
        const string update = "/Admin/SiteSettings/UpdatePaymentTimeouts";
        Assert.Contains("name=\"agencyHours\"", await IsolatedSaasHost.PageAsync(owner, page));
        var timeouts = new Dictionary<string, string>
        {
            ["creditCardMinutes"] = "30", ["bankTransferHours"] = "2", ["westernUnionHours"] = "6",
            ["agencyHours"] = "8", ["returnTab"] = "odeme"
        };
        using (var missingCsrf = await owner.PostAsync(update, new FormUrlEncodedContent(timeouts)))
            Assert.Equal(HttpStatusCode.BadRequest, missingCsrf.StatusCode);
        using (var saved = await IsolatedSaasHost.PostAsync(owner, page, update, timeouts))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        timeouts["agencyHours"] = "0";
        using (var invalid = await IsolatedSaasHost.PostAsync(owner, page, update, timeouts))
            Assert.Equal(HttpStatusCode.Redirect, invalid.StatusCode);
        Assert.Contains("Otel 8 saat içinde onaylamazsa talep düşer.", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency")));

        foreach (var hotel in new[] { a, b })
        {
            await using var scope = host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var settings = scope.ServiceProvider.GetRequiredService<ISiteSettingService>();
            Assert.Equal(hotel.Id == a.Id ? 8 : 24, AgencyApprovalTimeout.Hours(await settings.GetAllAsync()));
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = await db.Reservations.SingleAsync();
            row.CreatedAt = DateTime.UtcNow.AddHours(-10);
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<ReservationExpiryJob>().RunAsync(default);
        }
        Assert.Equal(ReservationStatus.Cancelled, await StatusAsync(host, a, own.Reservation));
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, b, foreign.Reservation));

        // The tenant filter prevents cancellation or notification of another hotel's request.
        using (var denied = await IsolatedSaasHost.PostAsync(portal, "/Agency", $"/Agency/Cancel/{foreign.Reservation}", new()))
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        using (var cancelled = await IsolatedSaasHost.PostAsync(otherPortal, "/Agency", $"/Agency/Cancel/{foreign.Reservation}", new()))
            Assert.Equal(HttpStatusCode.Redirect, cancelled.StatusCode);
        using (var repeated = await IsolatedSaasHost.PostAsync(otherPortal, "/Agency", $"/Agency/Cancel/{foreign.Reservation}", new()))
            Assert.Equal(HttpStatusCode.Redirect, repeated.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(ReservationStatus.Cancelled, (await db.Reservations.SingleAsync()).Status);
            var item = Assert.Single(await db.NotificationOutbox.ToListAsync());
            Assert.Equal(b.Id, item.TenantId);
            Assert.Equal(NotificationOutboxKind.AgencyCancellation, item.Kind);
            Assert.Equal(foreign.Reservation, JsonSerializer.Deserialize<AgencyCancellationPayload>(item.PayloadJson!)!.ReservationId);
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await db.NotificationOutbox.ToListAsync());
            (await db.Agencies.SingleAsync()).IsActive = false;
            await db.SaveChangesAsync();
        }

        var search = $"/Agency/Search?checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}&guestCount=2&childCount=0";
        foreach (var path in new[] { search, $"/Agency/CalendarData?roomId={a.Room}&year={Day.Year}&month={Day.Month}",
                     $"/Agency/CalculatePrice?roomId={a.Room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}&guestCount=2" })
        {
            using var denied = await portal.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
        using (var denied = await portal.GetAsync("/Agency/Statement")) AssertAgencyLogin(denied);
    }
}
