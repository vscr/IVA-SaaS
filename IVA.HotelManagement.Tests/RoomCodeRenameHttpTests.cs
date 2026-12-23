using System.Net;
using System.Text.Json;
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

public sealed class RoomCodeRenameHttpTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RealFormsPreserveOldCalendarAndEnforceCsrfTenantAndRoomEditPermission()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await Seed(host, "rename-a"); var b = await Seed(host, "rename-b");
        using var anonymous = host.Client(a.Host);
        var edit = $"/Admin/RoomManagement/Edit/{a.RoomId}";
        var rename = $"/Admin/RoomManagement/RenameCode/{a.RoomId}";
        var remove = $"/Admin/RoomManagement/RemoveCodeAlias/{a.RoomId}";
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync(edit)).StatusCode);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var oldIcal = await Ical(owner, "101", HttpStatusCode.OK);
        Assert.Contains("UID:", oldIcal); Assert.Contains("Synthetic rename-a", oldIcal);
        using (var noCsrf = await owner.PostAsync(rename, Body("202", "101"))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        var page = await IsolatedSaasHost.PageAsync(owner, edit);
        Assert.Contains($"/Admin/RoomManagement/RenameCode/{a.RoomId}", page);
        Assert.Equal("101", IsolatedSaasHost.Input(page, "expectedCode"));
        var token = IsolatedSaasHost.Input(page, "__RequestVerificationToken");
        using (var renamed = await Post(owner, rename, token, new() { ["newCode"] = "202", ["expectedCode"] = "101" }))
            Assert.Equal(HttpStatusCode.Redirect, renamed.StatusCode);
        Assert.Equal(oldIcal.Split('\n').Where(l => l.StartsWith("UID:")),
            (await Ical(owner, "202", HttpStatusCode.OK)).Split('\n').Where(l => l.StartsWith("UID:")));
        await Ical(owner, "101", HttpStatusCode.OK);
        page = await IsolatedSaasHost.PageAsync(owner, edit);
        Assert.Contains("RemoveCodeAlias", page); Assert.Contains("/Room/Calendar/101.ics", page);
        using (var foreign = await Post(owner, $"/Admin/RoomManagement/RenameCode/{b.RoomId}", token,
                   new() { ["newCode"] = "hidden", ["expectedCode"] = "101" })) Assert.Equal(HttpStatusCode.Redirect, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/Admin/RoomManagement/Edit/{b.RoomId}")).StatusCode);
        using var other = host.Client(b.Host);
        Assert.Contains("Synthetic rename-b", await Ical(other, "101", HttpStatusCode.OK));
        await Ical(other, "202", HttpStatusCode.NotFound);

        // A form opened before rename cannot recreate the old feed or disable the current one.
        var staleIcal = new Dictionary<string, string> { ["ical_booking_101"] = "stale", ["ical_airbnb_101"] = "stale", ["ical_hotels_101"] = "stale" };
        using (var stale = await Post(owner, "/UpdateIcalUrls", token, staleIcal)) Assert.Equal(HttpStatusCode.Redirect, stale.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.False(await db.SiteSettings.AnyAsync(s => s.Key == "ical_airbnb_101"));
            Assert.Equal("https://feeds.example.test/original", (await db.SiteSettings.SingleAsync(s => s.Key == "ical_airbnb_202")).Value);
        }

        await SetRole(host, a, owner, TenantRole.Staff);
        using (var denied = await Post(owner, rename, token, new() { ["newCode"] = "303", ["expectedCode"] = "202" })) AssertDenied(denied);
        using (var denied = await Post(owner, remove, token, new() { ["alias"] = "101" })) AssertDenied(denied);
        await SetRole(host, a, owner, TenantRole.Administrator);
        using (var allowed = await Post(owner, rename, token, new() { ["newCode"] = "303", ["expectedCode"] = "202" }))
            Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        Assert.Equal("303", IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "expectedCode"));
        await SetRole(host, a, owner, TenantRole.Staff);
        using (var denied = await Post(owner, remove, token, new() { ["alias"] = "101" })) AssertDenied(denied);
        await SetRole(host, a, owner, TenantRole.Owner);
        using (var noCsrf = await owner.PostAsync(remove, new FormUrlEncodedContent(new Dictionary<string, string> { ["alias"] = "101" })))
            Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        using (var removed = await Post(owner, remove, token, new() { ["alias"] = "101" })) Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
        await Ical(owner, "101", HttpStatusCode.NotFound);
        await Ical(owner, "202", HttpStatusCode.OK);
        await Ical(owner, "303", HttpStatusCode.OK);
    }

    private static async Task<string> Ical(HttpClient client, string code, HttpStatusCode expected)
    {
        using var response = await client.GetAsync($"/Room/Calendar/{code}.ics");
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.OK) Assert.Equal("text/calendar", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        return await response.Content.ReadAsStringAsync();
    }
    private static FormUrlEncodedContent Body(string code, string expected) => new(new Dictionary<string, string> { ["newCode"] = code, ["expectedCode"] = expected });
    private static Task<HttpResponseMessage> Post(HttpClient client, string url, string token, Dictionary<string, string> values)
    { values["__RequestVerificationToken"] = token; return client.PostAsync(url, new FormUrlEncodedContent(values)); }
    private static void AssertDenied(HttpResponseMessage response)
    { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Contains("/Admin/AccessDenied", response.Headers.Location!.OriginalString); }

    private sealed record Hotel(Guid Id, string Host, string Email, string OwnerId, int RoomId);
    private static async Task<Hotel> Seed(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope(); var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug, email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id); await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == result.Tenant.Id);
        tenant.AllowedModulesJson = JsonSerializer.Serialize(new[] { ModuleKeys.IcalSync });
        var room = new Room { RoomCode = "101", Name = "Synthetic " + slug, BasePrice = 100, IsActive = true };
        db.Rooms.Add(room); await db.SaveChangesAsync();
        db.Reservations.Add(new Reservation { RoomId = room.Id, GuestName = "Synthetic " + slug, GuestCount = 1,
            CheckInDate = DateTime.Today.AddDays(5), CheckOutDate = DateTime.Today.AddDays(6), Status = ReservationStatus.Confirmed });
        db.SiteSettings.Add(new SiteSetting { Key = "ical_airbnb_101", Value = "https://feeds.example.test/original" });
        await db.SaveChangesAsync();
        var owner = await db.TenantMemberships.SingleAsync(m => m.TenantId == result.Tenant.Id && m.Role == TenantRole.Owner);
        return new(result.Tenant.Id, domain.Host, email, owner.UserId, room.Id);
    }
    private static async Task SetRole(IsolatedSaasHost host, Hotel hotel, HttpClient client, TenantRole role)
    {
        await using var scope = host.Services.CreateAsyncScope(); var sp = scope.ServiceProvider;
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var membership = await db.TenantMemberships.SingleAsync(m => m.TenantId == hotel.Id && m.UserId == hotel.OwnerId);
        membership.Role = role; await db.SaveChangesAsync();
        using (var old = await client.GetAsync("/Admin/Calendar"))
        { Assert.Equal(HttpStatusCode.Redirect, old.StatusCode); Assert.Contains("/Admin/Login", old.Headers.Location!.OriginalString); }
        await IsolatedSaasHost.LoginAsync(client, hotel.Email);
    }
}
