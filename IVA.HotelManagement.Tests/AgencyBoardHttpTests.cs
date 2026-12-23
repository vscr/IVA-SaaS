using System.Net;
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
    public async Task AgencyBoardHttpRejectsInvalidPlansAndFreezesTheSelectedBoard()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "agency-board-a"); var b = await HotelAsync(host, "agency-board-b");
        await EnableAgencyAsync(host, a); var agency = await SeedAgencyAsync(host, a, "Board agency", "0000000082", 1000, false);
        int selectedId, nonrefId, inactiveId, hiddenId, foreignId;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Agencies.SingleAsync()).CanCreateConfirmedReservations = true;
            var room = await db.Rooms.SingleAsync(); room.PriceIncludesBreakfast = false; room.BreakfastPricePerPersonPerNight = 999;
            var plan = new RatePlan { Name = "Kahvaltılı seçenek", BoardType = BoardType.BedAndBreakfast, AdjustmentPercent = 20 };
            var nonref = new RatePlan { Name = "İade edilmez", NonRefundable = true, AdjustmentPercent = -10 };
            var inactive = new RatePlan { Name = "Pasif plan", IsActive = false };
            var hidden = new RatePlan { Name = "Gizli aynı öğün", BoardType = BoardType.RoomOnly, AdjustmentPercent = 10 };
            db.AddRange(plan, nonref, inactive, hidden); await db.SaveChangesAsync();
            (selectedId, nonrefId, inactiveId, hiddenId) = (plan.Id, nonref.Id, inactive.Id, hidden.Id);
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var foreign = new RatePlan { Name = "Other hotel", BoardType = BoardType.BedAndBreakfast };
            db.RatePlans.Add(foreign); await db.SaveChangesAsync(); foreignId = foreign.Id;
        }
        using var portal = host.Client(a.Host); await StartAgencyPortalSessionAsync(portal, "0000000082");
        var prices = $"/Agency/CalculatePrice?roomId={a.Room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(3):yyyy-MM-dd}&guestCount=2";
        Assert.Equal(3000, (await JsonAsync(portal, prices)).GetProperty("total").GetDecimal());
        Assert.Equal(3600, (await JsonAsync(portal, prices + $"&ratePlanId={selectedId}")).GetProperty("total").GetDecimal());
        foreach (var id in new[] { nonrefId, inactiveId, hiddenId, foreignId, int.MaxValue })
        {
            using var denied = await portal.GetAsync(prices + $"&ratePlanId={id}");
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
            Assert.Contains("Seçilen fiyat seçeneği", System.Text.Json.JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
            var invalid = AgencyForm(a.Room); invalid["RatePlanId"] = id.ToString();
            using var response = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Reserve", invalid);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }
        var input = AgencyForm(a.Room); input["RatePlanId"] = selectedId.ToString(); input["CheckOutDate"] = Day.AddDays(3).ToString("yyyy-MM-dd");
        using (var created = await IsolatedSaasHost.PostAsync(portal, "/Agency", "/Agency/Reserve", input)) Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        int reservation;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.Reservations.SingleAsync();
            reservation = row.Id; Assert.Equal(3600m, row.TotalPrice); Assert.True(row.BreakfastIncluded);
            Assert.Equal(BoardType.BedAndBreakfast, row.BoardType); Assert.Equal("Kahvaltılı seçenek", row.RatePlanName);
            Assert.Empty(await db.PaymentEntries.ToListAsync());
        }
        var listing = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, "/Agency?tab=reservations"));
        Assert.Contains("Oda + Kahvaltı", listing); Assert.Contains("Kahvaltılı seçenek", listing);
        Assert.DoesNotContain("name=\"BreakfastIncluded\"", listing); Assert.Contains("name=\"RatePlanId\"", listing);
        var statement = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(portal, $"/Agency/Statement?from={Day:yyyy-MM-dd}&to={Day.AddDays(3):yyyy-MM-dd}"));
        Assert.Contains("Kahvaltılı seçenek", statement); Assert.Contains("Oda + Kahvaltı", statement);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var detail = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{reservation}"));
        Assert.Contains("Kahvaltılı seçenek", detail); Assert.Contains("Oda + Kahvaltı", detail);
        var nightly = await IsolatedSaasHost.PageAsync(owner, "/Admin/Prices");
        Assert.DoesNotContain("BreakfastPricePerPersonPerNight", nightly);
        Assert.Contains("Kahvaltı fiyatı Fiyat seçeneklerinden gelir", WebUtility.HtmlDecode(nightly));
        var invalidEdit = AgencyForm(a.Room); invalidEdit["RatePlanId"] = foreignId.ToString();
        using (var rejected = await IsolatedSaasHost.PostAsync(portal, "/Agency", $"/Agency/Update/{reservation}", invalidEdit)) Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(3600m, (await db.Reservations.SingleAsync()).TotalPrice);
            (await db.Agencies.SingleAsync()).IsActive = false; await db.SaveChangesAsync();
        }
        using var inactiveAgency = await portal.GetAsync(prices);
        Assert.Equal(HttpStatusCode.Unauthorized, inactiveAgency.StatusCode); // Session validation rejects the inactive agency before MVC.
    }
}
