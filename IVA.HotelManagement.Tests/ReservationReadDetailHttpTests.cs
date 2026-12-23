using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("TL", "₺")]
    [InlineData("USD", "$")]
    public async Task ReservationReadDetailHttpUsesHistoricalExtraSnapshotsAndPreservesAmounts(string currency, string symbol)
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "read-extras-a"); var b = await HotelAsync(host, "read-extras-b");
        int id, empty, foreign;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var catalogs = Enumerable.Range(1, 3).Select(i => new ExtraService { Name = "CURRENT HIDDEN " + i, IsActive = false, PricingType = ExtraServicePricingType.FixedPerReservation }).ToArray();
            db.ExtraServices.AddRange(catalogs); await db.SaveChangesAsync();
            var row = ReadStay(a.Room, Day, "Snapshot guest"); row.Currency = currency; row.TotalPrice = 500.50m; row.PaidAmount = 25.25m;
            row.ExtraServices = [
                new() { ExtraServiceId = catalogs[0].Id, ExtraServiceName = "Historical <script>alert(1)</script>", Price = 10.01m, TotalAmount = 10.01m, PricingType = ExtraServicePricingType.FixedPerReservation },
                new() { ExtraServiceId = catalogs[1].Id, ExtraServiceName = "Historical shuttle", Price = 1.25m, TotalAmount = 7.31m, PricingType = ExtraServicePricingType.PerPersonPerNight },
                new() { ExtraServiceId = catalogs[2].Id, ExtraServiceName = "Historical welcome", Price = 0, TotalAmount = 0, PricingType = ExtraServicePricingType.FixedPerReservation }
            ];
            var noExtras = ReadStay(a.Room, Day.AddDays(5), "No extras");
            db.Reservations.AddRange(row, noExtras); await db.SaveChangesAsync(); id = row.Id; empty = noExtras.Id;
            db.RoomExtraServices.AddRange(catalogs.Select(c => new RoomExtraService { RoomId = a.Room, ExtraServiceId = c.Id, Price = 999.99m }));
            db.GuestProfiles.Add(new() { Key = GuestKey.Of(row.GuestPhone, null)!, Note = "PRIVATE PROFILE NOTE" }); await db.SaveChangesAsync();
            var dto = await scope.ServiceProvider.GetRequiredService<IReservationService>().GetConfirmationAsync(id);
            Assert.Equal(17.32m, dto!.ExtrasTotal); Assert.Equal(3, dto.ExtraServices.Count);
            Assert.Equal(7.31m, dto.ExtraServices.Single(e => e.Name == "Historical shuttle").TotalAmount);
            Assert.Equal(1.25m, dto.ExtraServices.Single(e => e.Name == "Historical shuttle").UnitPrice);
            Assert.Equal(currency, dto.Currency); Assert.Equal(500.50m, dto.TotalPrice); Assert.Equal(25.25m, dto.PaidAmount);
            Assert.Empty((await scope.ServiceProvider.GetRequiredService<IReservationService>().GetConfirmationAsync(empty))!.ExtraServices);
            Assert.Equal(51,(await db.Database.GetAppliedMigrationsAsync()).Count()); Assert.False(db.Database.HasPendingModelChanges());
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = ReadStay(b.Room, Day, "FOREIGN PRIVATE");
            db.Reservations.Add(row); await db.SaveChangesAsync(); foreign = row.Id;
            Assert.Null(await scope.ServiceProvider.GetRequiredService<IReservationService>().GetConfirmationAsync(id));
        }
        var before = await ReadDigest(host);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var response = await owner.GetAsync($"/Admin/ReservationManagement/Detail/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl!.NoStore);
        var html = await response.Content.ReadAsStringAsync(); var extras = ExtraSection(html); var text = WebUtility.HtmlDecode(extras);
        Assert.Contains("Historical <script>alert(1)</script>", text); Assert.DoesNotContain("<script>alert(1)</script>", extras);
        Assert.Contains("Sabit (tek seferlik)", text); Assert.Contains("Yetişkin başı / gece", text);
        foreach (var amount in new[] { "10,01", "1,25", "7,31", "0,00" }) Assert.Contains(symbol + amount, text);
        Assert.Contains("Historical welcome", text); Assert.DoesNotContain("CURRENT HIDDEN", text); Assert.DoesNotContain("999,99", text);
        Assert.Contains(symbol + "500,50", WebUtility.HtmlDecode(html)); Assert.Contains(symbol + "483,18", WebUtility.HtmlDecode(html));
        Assert.Contains("Ek hizmet seçilmedi.", WebUtility.HtmlDecode(ExtraSection(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{empty}"))));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/Admin/ReservationManagement/Detail/{foreign}")).StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        Assert.Contains("Historical shuttle", await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{id}"));
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        var staff = await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{id}");
        Assert.Contains("Historical shuttle", staff); Assert.DoesNotContain("PRIVATE PROFILE NOTE", staff); Assert.DoesNotContain("FOREIGN PRIVATE", staff);
        Assert.Equal(before, await ReadDigest(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReservationReadDetailHttpPreviewBadgesCountPriorDatesWithinTenantAndRespectStaffAndLicense()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "read-preview-a"); var b = await HotelAsync(host, "read-preview-b");
        int single, group, fresh, agencyTarget, foreign;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var rows = new[] {
                ReadStay(a.Room, Day.AddDays(-60), "Old group first", ReservationStatus.CheckedOut),
                ReadStay(a.Room, Day.AddDays(-60), "Old group second", ReservationStatus.CheckedOut),
                ReadStay(a.Room, Day.AddDays(-30), "Old separate", ReservationStatus.CheckedOut),
                ReadStay(a.Room, Day.AddDays(-40), "Cancelled", ReservationStatus.Cancelled),
                ReadStay(a.Room, Day.AddDays(-20), "No show", ReservationStatus.NoShow),
                ReadStay(a.Room, Day.AddDays(-10), "Agency history", source: ReservationSources.Agency),
                ReadStay(a.Room, Day, "Single <img src=x onerror=alert(1)>"),
                ReadStay(a.Room, Day, "Group first", group: "GRP-READ"),
                ReadStay(a.Room, Day, "Group second", group: "GRP-READ"),
                ReadStay(a.Room, Day, "Fresh"),
                ReadStay(a.Room, Day, "Agency target", source: ReservationSources.Agency)
            };
            rows[9].GuestPhone = "0000000099";
            db.Reservations.AddRange(rows); db.GuestProfiles.Add(new() { Key = GuestKey.Of(rows[0].GuestPhone, null)!, Note = "PRIVATE PREVIEW NOTE" });
            await db.SaveChangesAsync(); single = rows[6].Id; group = rows[7].Id; fresh = rows[9].Id; agencyTarget = rows[10].Id;
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = ReadStay(b.Room, Day.AddDays(-15), "FOREIGN PREVIEW");
            db.Reservations.Add(row); await db.SaveChangesAsync(); foreign = row.Id;
        }
        var before = await ReadDigest(host);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var response = await owner.GetAsync($"/Admin/Dashboard/Preview/{single}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl!.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Tekrar gelen · 2", WebUtility.HtmlDecode(html)); Assert.Contains("data-prior-stays=\"2\"", html);
        Assert.DoesNotContain("<img src=x onerror=alert(1)>", html); Assert.DoesNotContain("PRIVATE PREVIEW NOTE", html);
        var grouped = await IsolatedSaasHost.PageAsync(owner, $"/Admin/Dashboard/Preview/{group}");
        Assert.Equal(2, Regex.Matches(grouped, "data-prior-stays=\"2\"").Count); Assert.DoesNotContain("PRIVATE PREVIEW NOTE", grouped);
        foreach (var id in new[] { fresh, agencyTarget }) Assert.DoesNotContain("data-prior-stays", await IsolatedSaasHost.PageAsync(owner, $"/Admin/Dashboard/Preview/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/Admin/Dashboard/Preview/{foreign}")).StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        Assert.Contains("data-prior-stays=\"2\"", await IsolatedSaasHost.PageAsync(owner, $"/Admin/Dashboard/Preview/{single}"));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Synthetic expired"), platform.Id);
        }
        Assert.Contains("data-prior-stays=\"2\"", await IsolatedSaasHost.PageAsync(owner, $"/Admin/Dashboard/Preview/{single}"));
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync($"/Admin/Dashboard/Preview/{single}"))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using var anonymous = host.Client(a.Host); using var challenged = await anonymous.GetAsync($"/Admin/Dashboard/Preview/{single}"); AssertLoginChallenge(challenged);
        Assert.Equal(before, await ReadDigest(host));
    }

    private static Reservation ReadStay(int room, DateTime day, string name, ReservationStatus status = ReservationStatus.Pending,
        string source = ReservationSources.Direct, string? group = null) => new()
    {
        RoomId = room, GuestName = name, GuestPhone = "+90 555 123 4567", GuestCount = 2, CheckInDate = day,
        CheckOutDate = day.AddDays(2), TotalPrice = 500.50m, PaidAmount = 0, Status = status, Source = source, Currency = "TL", ExternalId = group
    };
    private static string ExtraSection(string html)
    {
        var section = Regex.Match(html, "<div class=\"dg-row\" id=\"reservationExtras\">(.*?)</div>", RegexOptions.Singleline);
        Assert.True(section.Success); return section.Groups[1].Value;
    }
    private static async Task<string> ReadDigest(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var data = new {
            Reservations = await db.Reservations.IgnoreQueryFilters().OrderBy(r => r.Id).Select(r => new { r.Id, r.TenantId, r.TotalPrice, r.PaidAmount, r.Status, r.Currency, r.UpdatedAt }).ToListAsync(),
            Extras = await db.ReservationExtraServices.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => new { e.Id, e.TenantId, e.ReservationId, e.ExtraServiceName, e.Price, e.TotalAmount, e.PricingType }).ToListAsync(),
            Ledger = await db.PaymentEntries.IgnoreQueryFilters().OrderBy(e => e.Id).Select(e => new { e.Id, e.TenantId, e.Amount }).ToListAsync(),
            Payments = await db.Payments.IgnoreQueryFilters().CountAsync()
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
    }
}
