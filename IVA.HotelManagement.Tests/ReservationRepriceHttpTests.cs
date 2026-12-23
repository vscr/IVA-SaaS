using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepriceSuggestionUsesSharedPlanChildAndSnapshotExtrasWithoutWritingThenEditKeepsManualPrice()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "reprice-total");
        var (id, plan) = await RepriceBookingAsync(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        var before = await RepriceDigestAsync(host, hotel);
        var quote = await JsonAsync(owner, RepriceUrl(id, hotel.Room));
        Assert.True(quote.GetProperty("success").GetBoolean()); Assert.True(quote.GetProperty("eligible").GetBoolean());
        Assert.Equal(504m, quote.GetProperty("roomPrice").GetDecimal());
        Assert.Equal(69m, quote.GetProperty("childFee").GetDecimal());
        Assert.Equal(99.5m, quote.GetProperty("extrasTotal").GetDecimal());
        Assert.Equal(672.5m, quote.GetProperty("totalPrice").GetDecimal());
        Assert.Equal(1000m, quote.GetProperty("currentTotal").GetDecimal()); Assert.Equal(700m, quote.GetProperty("paidAmount").GetDecimal());
        Assert.True(quote.GetProperty("available").GetBoolean()); Assert.Empty(quote.GetProperty("conflicts").EnumerateArray());
        Assert.Contains("Plan reprice-total", quote.GetProperty("ratePlanName").GetString());
        var create = await JsonAsync(owner, "/Admin/ReservationManagement/CalculatePrice" +
            $"?roomId={hotel.Room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(3):yyyy-MM-dd}&guestCount=3&childAges=9&ratePlanId={plan}");
        Assert.Equal(quote.GetProperty("roomPrice").GetDecimal(), create.GetProperty("roomPrice").GetDecimal());
        Assert.Equal(quote.GetProperty("childFee").GetDecimal(), create.GetProperty("childFee").GetDecimal());
        Assert.Equal(573m, create.GetProperty("totalPrice").GetDecimal());
        Assert.False(create.GetProperty("available").GetBoolean()); // Create still counts this booking.
        Assert.Equal(before, await RepriceDigestAsync(host, hotel));
        var editPath = $"/Admin/ReservationManagement/Edit/{id}";
        var html = await IsolatedSaasHost.PageAsync(owner, editPath);
        Assert.Contains("admin-reservation-reprice.js", html); Assert.Contains("data-reprice-url=", html);
        var form = PanelPlanForm(hotel, null);
        form["Id"] = id.ToString(); form["Version"] = IsolatedSaasHost.Input(html, "Version");
        form["CheckOutDate"] = Day.AddDays(3).ToString("yyyy-MM-dd"); form["GuestCount"] = "3";
        form["TotalPrice"] = "672.50"; form["PaidAmount"] = "0";
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, editPath, editPath, form))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var error = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("Toplam tutar alınan ödemenin (₺700,00) altına düşürülemez.", error);
        }
        Assert.Equal(before, await RepriceDigestAsync(host, hotel));
        form["TotalPrice"] = "750.25"; // Accepted manual amount; PaidAmount is never editable.
        using (var saved = await IsolatedSaasHost.PostAsync(owner, editPath, editPath, form))
            Assert.True(saved.StatusCode == HttpStatusCode.Redirect, await saved.Content.ReadAsStringAsync());
        await using var scope = await RepriceScopeAsync(host, hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.Reservations.SingleAsync(r => r.Id == id);
        Assert.Equal(750.25m, row.TotalPrice); Assert.Equal(700m, row.PaidAmount);
        Assert.Equal(555m, row.PrepaymentAmount); Assert.Equal(7m, row.TaxVatRate);
        Assert.Equal(2m, row.TaxAccommodationRate); Assert.Equal(BoardType.HalfBoard, row.BoardType);
        Assert.Equal("Frozen policy", row.CancellationPolicyText); Assert.Equal(Day.AddDays(-7), row.FreeCancellationUntil);
        Assert.Equal(48.25m, await db.ReservationExtraServices.SumAsync(e => e.TotalAmount));
        Assert.Equal(700m, (await db.PaymentEntries.SingleAsync()).Amount);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepriceSuggestionExcludesSelfKeepsOtherConflictDatesAndRejectsInvalidStayLikeCreate()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "reprice-conflict"); var (id, _) = await RepriceBookingAsync(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        Assert.True((await JsonAsync(owner, RepriceUrl(id, hotel.Room))).GetProperty("available").GetBoolean());
        await using (var scope = await RepriceScopeAsync(host, hotel.Id))
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Reservations.Add(new Reservation { RoomId = hotel.Room, GuestName = "Other booking",
                CheckInDate = Day.AddDays(2), CheckOutDate = Day.AddDays(5), GuestCount = 1,
                Status = ReservationStatus.Confirmed, TotalPrice = 100 });
            await db.SaveChangesAsync();
        }
        var before = await RepriceDigestAsync(host, hotel);
        var quote = await JsonAsync(owner, RepriceUrl(id, hotel.Room));
        Assert.True(quote.GetProperty("eligible").GetBoolean()); Assert.False(quote.GetProperty("available").GetBoolean());
        var conflict = Assert.Single(quote.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(Day.AddDays(2).ToString("yyyy-MM-dd"), conflict.GetProperty("checkIn").GetString());
        Assert.Equal(Day.AddDays(5).ToString("yyyy-MM-dd"), conflict.GetProperty("checkOut").GetString());
        Assert.Equal(2, conflict.EnumerateObject().Count());
        foreach (var change in new[] {
            ("checkIn=" + Day.ToString("yyyy-MM-dd"), "checkIn=bad"),
            ("checkOut=" + Day.AddDays(3).ToString("yyyy-MM-dd"), "checkOut=" + Day.ToString("yyyy-MM-dd")),
            ("guestCount=3", "guestCount=8"), ("childAges=9", "childAges=99") })
        {
            var url = RepriceUrl(id, hotel.Room).Replace(change.Item1, change.Item2);
            var rejected = await JsonAsync(owner, url); Assert.False(rejected.GetProperty("success").GetBoolean());
            var create = await JsonAsync(owner, url.Replace("RepriceSuggestion/" + id, "CalculatePrice"));
            Assert.Equal(create.GetProperty("message").GetString(), rejected.GetProperty("reason").GetString());
        }
        Assert.Equal(before, await RepriceDigestAsync(host, hotel));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepriceSuggestionExplainsCurrencyChannelAgencyAndMissingPlanAndHidesClosedBookings()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "reprice-reasons"); var (id, plan) = await RepriceBookingAsync(host, hotel);
        using var owner = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        foreach (var mode in new[] { "currency", "ota", "external", "agency", "inactive", "deleted", "cancelled", "checkedout", "standard" })
        {
            await using (var scope = await RepriceScopeAsync(host, hotel.Id))
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.Reservations.SingleAsync();
                row.Currency = mode == "currency" ? "USD" : "TL"; row.Source = mode == "ota" ? ReservationSources.Booking : ReservationSources.Direct;
                row.ExternalId = mode == "external" ? "synthetic-remote" : null;
                row.AgencyId = null; row.Status = mode == "cancelled" ? ReservationStatus.Cancelled
                    : mode == "checkedout" ? ReservationStatus.CheckedOut : ReservationStatus.Confirmed;
                if (mode == "agency") { var agency = new Agency { Name = "Synthetic agency" }; db.Agencies.Add(agency); await db.SaveChangesAsync(); row.AgencyId = agency.Id; }
                var rate = await db.RatePlans.SingleOrDefaultAsync(r => r.Id == plan);
                if (rate != null) { rate.IsActive = mode != "inactive"; if (mode == "deleted") db.RatePlans.Remove(rate); }
                if (mode == "standard") row.RatePlanName = null;
                await db.SaveChangesAsync();
            }
            var before = await RepriceDigestAsync(host, hotel);
            var result = await JsonAsync(owner, RepriceUrl(id, hotel.Room));
            Assert.True(result.GetProperty("success").GetBoolean());
            if (mode == "standard") {
                Assert.True(result.GetProperty("eligible").GetBoolean()); Assert.Equal("Standart", result.GetProperty("ratePlanName").GetString());
            } else {
                Assert.False(result.GetProperty("eligible").GetBoolean());
                var reason = result.GetProperty("reason").GetString();
                if (mode is "cancelled" or "checkedout") Assert.Null(reason);
                else Assert.Equal(mode switch {
                    "currency" => "Fiyat önerisi TL tarifesidir; döviz dönüşümü yapılmaz. Tutarı seçilen para biriminde elle girin.",
                    "ota" or "external" => "Kanal rezervasyonu; fiyat kanaldan gelir.",
                    "agency" => "Acente rezervasyonu; fiyat acente anlaşmasından gelir.",
                    _ => "Fiyat planı artık sunulmuyor; tutarı elle girin." }, reason);
                Assert.Equal(JsonValueKind.Null, result.GetProperty("totalPrice").ValueKind);
            }
            Assert.Equal(before, await RepriceDigestAsync(host, hotel));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task RepriceSuggestionReturns404ForAnotherTenantAndDeniesUsersWithoutEditPermission()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "reprice-access-a"); var b = await HotelAsync(host, "reprice-access-b");
        var (id, _) = await RepriceBookingAsync(host, a); var (foreign, _) = await RepriceBookingAsync(host, b);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using (var denied = await owner.GetAsync(RepriceUrl(foreign, a.Room))) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var foreignRoom = await JsonAsync(owner, RepriceUrl(id, b.Room));
        Assert.False(foreignRoom.GetProperty("success").GetBoolean());
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        Assert.True((await JsonAsync(owner, RepriceUrl(id, a.Room))).GetProperty("eligible").GetBoolean());
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync(RepriceUrl(id, a.Room))) {
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString);
        }
        using var anonymous = host.Client(a.Host); AssertLoginChallenge(await anonymous.GetAsync(RepriceUrl(id, a.Room)));
    }

    private static async Task<Microsoft.Extensions.DependencyInjection.AsyncServiceScope> RepriceScopeAsync(IsolatedSaasHost host, Guid tenant)
    {
        var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenant);
        return scope;
    }

    private static string RepriceUrl(int id, int room) => $"/Admin/ReservationManagement/RepriceSuggestion/{id}" +
        $"?roomId={room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(3):yyyy-MM-dd}&guestCount=3&childAges=9";

    private static async Task<(int Id, int Plan)> RepriceBookingAsync(IsolatedSaasHost host, Hotel hotel)
    {
        var plan = await PanelPlanAsync(host, hotel, false);
        await using var scope = await RepriceScopeAsync(host, hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var room = await db.Rooms.SingleAsync(r => r.Id == hotel.Room); room.Capacity = 4; room.ExtraGuestPrice = 20m;
        var row = new Reservation { RoomId = hotel.Room, GuestName = "R1 Synthetic Guest", GuestCount = 2,
            ChildCount = 1, ChildAges = "9", CheckInDate = Day, CheckOutDate = Day.AddDays(2), TotalPrice = 1000,
            Status = ReservationStatus.Confirmed, RatePlanName = (await db.RatePlans.SingleAsync()).Name,
            PrepaymentAmount = 555, PrepaymentNights = 1, FreeCancellationUntil = Day.AddDays(-7),
            CancellationPolicyText = "Frozen policy", TaxVatRate = 7, TaxAccommodationRate = 2, BoardType = BoardType.HalfBoard };
        var nightly = new ExtraService { Name = "Current catalog name", PricingType = ExtraServicePricingType.PerPersonPerNight, IsActive = false };
        var fixedService = new ExtraService { Name = "Fixed catalog", IsActive = false };
        row.ExtraServices.Add(new() { ExtraService = nightly, ExtraServiceName = "Stored nightly name", PricingType = ExtraServicePricingType.PerPersonPerNight, Price = 10.25m, TotalAmount = 41m });
        row.ExtraServices.Add(new() { ExtraService = fixedService, ExtraServiceName = "Stored fixed name", Price = 7.25m, TotalAmount = 7.25m });
        db.Reservations.Add(row); db.RoomExtraServices.Add(new() { RoomId = hotel.Room, ExtraService = nightly, Price = 999.99m });
        await db.SaveChangesAsync();
        var collected = await scope.ServiceProvider.GetRequiredService<IPaymentLedgerService>().CollectAsync(
            row.Id, 700m, PaymentMethods.Cash, null, "Synthetic advance", "test");
        Assert.True(collected.Success, collected.Error);
        return (row.Id, plan);
    }

    private static async Task<string> RepriceDigestAsync(IsolatedSaasHost host, Hotel hotel)
    {
        await using var scope = await RepriceScopeAsync(host, hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return JsonSerializer.Serialize(new {
            Rows = await db.Reservations.AsNoTracking().OrderBy(r => r.Id).Select(r => new {
                r.Id, r.RoomId, r.CheckInDate, r.CheckOutDate, r.GuestCount, r.ChildAges, r.TotalPrice, r.PaidAmount,
                r.RatePlanName, r.PrepaymentAmount, r.PrepaymentNights, r.FreeCancellationUntil, r.CancellationPolicyText,
                r.NonRefundable, r.BoardType, r.BreakfastIncluded, r.TaxVatRate, r.TaxAccommodationRate, r.UpdatedAt }).ToListAsync(),
            Extras = await db.ReservationExtraServices.AsNoTracking().OrderBy(e => e.Id).Select(e => new { e.Price, e.TotalAmount, e.ExtraServiceName }).ToListAsync(),
            Ledger = await db.PaymentEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => new { e.Id, e.Amount }).ToListAsync(),
            Payments = await db.Payments.CountAsync()
        });
    }
}
