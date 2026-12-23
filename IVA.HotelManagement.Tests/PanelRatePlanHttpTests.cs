using System.Net;
using IVA.HotelManagement.Core.DTOs;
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
    private const string PanelCreatePath = "/Admin/ReservationManagement/Create";

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PanelRatePlanHttpSuggestionMatchesWebsiteAndFreezesManualPriceAndPolicy(bool nonRefundable)
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "plan-save-a"); var b = await HotelAsync(host, "plan-save-b");
        var plan = await PanelPlanAsync(host, a, nonRefundable); var foreign = await PanelPlanAsync(host, b, false);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using (var response = await owner.GetAsync(PanelCreatePath + $"?roomId={a.Room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.True(response.Headers.CacheControl!.NoStore);
            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("name=\"RatePlanId\"", html); Assert.Contains("plan-save-a", html); Assert.DoesNotContain("plan-save-b", html);
            Assert.DoesNotContain("<script>plan", html); Assert.Contains("reservation-create.js", html);
            Assert.Equal("0", IsolatedSaasHost.Input(html, "PaidAmount"));
        }
        var before = await PanelPlanDigestAsync(host);
        var quote = await JsonAsync(owner, PanelQuoteUrl(a.Room, plan));
        Assert.True(quote.GetProperty("success").GetBoolean());
        Assert.Equal(300m, quote.GetProperty("roomPrice").GetDecimal()); Assert.Equal(46m, quote.GetProperty("childFee").GetDecimal());
        Assert.Equal(346m, quote.GetProperty("totalPrice").GetDecimal()); Assert.Equal("TL", quote.GetProperty("currency").GetString());
        Assert.Equal(nonRefundable, quote.GetProperty("nonRefundable").GetBoolean());
        Assert.Equal(before, await PanelPlanDigestAsync(host));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var website = await scope.ServiceProvider.GetRequiredService<IReservationService>().QuoteAsync([new() {
                RoomId = a.Room, CheckInDate = Day, CheckOutDate = Day.AddDays(2), GuestName = "Website quote",
                GuestCount = 2, ChildCount = 1, ChildAges = [9], RatePlanId = plan }]);
            Assert.True(website.Success); Assert.Equal(346m, website.Total);
        }
        var invalid = PanelPlanForm(a, plan); invalid["GuestName"] = "";
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, invalid))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); var html = await rejected.Content.ReadAsStringAsync();
            Assert.Equal("123.45", IsolatedSaasHost.Input(html, "TotalPrice"));
            Assert.Contains("data-preserve-price=\"true\"", html);
            Assert.Matches($"<option selected=\"selected\" value=\"{plan}\">|<option value=\"{plan}\" selected=\"selected\">", html);
            Assert.DoesNotContain("plan-save-b", html);
        }
        using (var created = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, PanelPlanForm(a, plan)))
            Assert.True(created.StatusCode == HttpStatusCode.Redirect, WebUtility.HtmlDecode(await created.Content.ReadAsStringAsync()));
        int id;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.Reservations.SingleAsync(); id = row.Id;
            Assert.Equal(123.45m, row.TotalPrice); Assert.Equal(0, row.PaidAmount); Assert.Equal(ReservationStatus.Confirmed, row.Status);
            Assert.Equal(ReservationSources.Direct, row.Source); Assert.Equal("TL", row.Currency); Assert.Equal("9", row.ChildAges);
            Assert.Equal("Plan plan-save-a <script>plan</script>", row.RatePlanName); Assert.Equal(nonRefundable, row.NonRefundable);
            Assert.Equal(123.45m, row.PrepaymentAmount); Assert.Equal(nonRefundable ? 2 : 1, row.PrepaymentNights);
            Assert.Equal(nonRefundable ? null : Day.AddDays(-7), row.FreeCancellationUntil);
            Assert.NotNull(row.CancellationPolicyText); Assert.Null(row.TermsAcceptedAt); Assert.Null(row.TaxVatRate);
            Assert.Empty(await db.PaymentEntries.ToListAsync()); Assert.Empty(await db.Payments.ToListAsync());
            Assert.Equal(51,(await db.Database.GetAppliedMigrationsAsync()).Count()); Assert.False(db.Database.HasPendingModelChanges());
            Assert.True(await scope.ServiceProvider.GetRequiredService<IRatePlanService>().DeleteAsync(plan));
            var service = scope.ServiceProvider.GetRequiredService<IReservationService>(); var edit = (await service.GetForEditAsync(id))!;
            edit.RatePlanId = foreign; edit.IsAdminOverride = true; edit.Notes = "Notes only";
            Assert.True((await service.UpdateReservationAsync(edit)).Success);
        }
        var detail = await IsolatedSaasHost.PageAsync(owner, $"/Admin/ReservationManagement/Detail/{id}");
        Assert.Contains("Plan plan-save-a", detail); Assert.DoesNotContain("<script>plan</script>", detail);
        Assert.Contains("123,45", WebUtility.HtmlDecode(detail));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var row = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations.SingleAsync();
            Assert.Equal("Plan plan-save-a <script>plan</script>", row.RatePlanName); Assert.Equal(nonRefundable, row.NonRefundable);
            Assert.Equal(123.45m, row.PrepaymentAmount); Assert.Equal("Notes only", row.Notes);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelRatePlanHttpRejectsForeignInactiveDeletedMalformedAndCurrencyWithoutWrites()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "plan-invalid-a"); var b = await HotelAsync(host, "plan-invalid-b");
        var active = await PanelPlanAsync(host, a, false); var foreign = await PanelPlanAsync(host, b, true);
        int inactive, deleted;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var row = new RatePlan { Name = "Inactive local plan", IsActive = false, AdjustmentPercent = -5 };
            db.RatePlans.Add(row); await db.SaveChangesAsync(); inactive = row.Id;
            row = new RatePlan { Name = "Deleted local plan", IsActive = true, AdjustmentPercent = -5 };
            db.RatePlans.Add(row); await db.SaveChangesAsync(); deleted = row.Id; db.Remove(row); await db.SaveChangesAsync();
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var before = await PanelPlanDigestAsync(host);
        foreach (var plan in new[] { foreign, inactive, deleted, -1, 0, int.MaxValue })
        {
            Assert.False((await JsonAsync(owner, PanelQuoteUrl(a.Room, plan))).GetProperty("success").GetBoolean());
            using var rejected = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, PanelPlanForm(a, plan));
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); var html = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("Lütfen yeniden seçin", html); Assert.DoesNotContain("plan-invalid-b", html);
        }
        var standardUrl = PanelQuoteUrl(a.Room, null);
        foreach (var url in new[] { standardUrl + "&ratePlanId=bogus", standardUrl.Replace("guestCount=2", "guestCount=9"),
            standardUrl.Replace("childAges=9", "childAges=17"), standardUrl + "&currency=USD",
            standardUrl.Replace($"checkIn={Day:yyyy-MM-dd}", "checkIn=bad") })
            Assert.False((await JsonAsync(owner, url)).GetProperty("success").GetBoolean());
        Assert.False((await JsonAsync(owner, PanelQuoteUrl(b.Room, active))).GetProperty("success").GetBoolean());
        var currency = PanelPlanForm(a, active); currency["Currency"] = "USD";
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, currency))
        { Assert.Equal(HttpStatusCode.OK, rejected.StatusCode); Assert.Contains("TL tarifesini", WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync())); }
        Assert.Equal(before, await PanelPlanDigestAsync(host));
        // The service independently rejects a plan deactivated after the form was loaded.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = await db.RatePlans.SingleAsync(p => p.Id == active);
            row.IsActive = false; await db.SaveChangesAsync();
            var result = await scope.ServiceProvider.GetRequiredService<IReservationService>().CreateReservationAsync(new() {
                RoomId = a.Room, GuestName = "Must not save", GuestCount = 2, CheckInDate = Day, CheckOutDate = Day.AddDays(2),
                RatePlanId = active, IsAdminOverride = true, TotalPriceOverride = 1 });
            Assert.False(result.Success); Assert.Empty(await db.Reservations.ToListAsync());
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelRatePlanHttpPreservesRolesCsrfAndReadOnly()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "plan-access"); var plan = await PanelPlanAsync(host, a, true);
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var before = await PanelPlanDigestAsync(host);
        using (var csrf = await owner.PostAsync(PanelCreatePath, new FormUrlEncodedContent(PanelPlanForm(a, plan))))
            Assert.Equal(HttpStatusCode.BadRequest, csrf.StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Administrator);
        Assert.True((await JsonAsync(owner, PanelQuoteUrl(a.Room, plan))).GetProperty("success").GetBoolean());
        var token = IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, PanelCreatePath), "__RequestVerificationToken");
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        foreach (var path in new[] { PanelCreatePath, PanelQuoteUrl(a.Room, plan) })
        {
            using var denied = await owner.GetAsync(path); Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString);
        }
        var form = PanelPlanForm(a, plan); form["__RequestVerificationToken"] = token;
        using (var denied = await owner.PostAsync(PanelCreatePath, new FormUrlEncodedContent(form)))
        { Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode); Assert.Contains("AccessDenied", denied.Headers.Location!.OriginalString); }
        using var anonymous = host.Client(a.Host); AssertLoginChallenge(await anonymous.GetAsync(PanelQuoteUrl(a.Room, plan)));
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Owner);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var platform = await db.Users.SingleAsync(u => u.Email == IsolatedSaasHost.PlatformEmail);
            await scope.ServiceProvider.GetRequiredService<TenantSubscriptionService>().UpdateAsync(a.Id,
                new(DateOnly.FromDateTime(DateTime.Today).AddDays(-40), DateOnly.FromDateTime(DateTime.Today).AddDays(-20), 1000, SubscriptionState.Active, 0, "Expired synthetic"), platform.Id);
        }
        Assert.True((await JsonAsync(owner, PanelQuoteUrl(a.Room, plan))).GetProperty("success").GetBoolean());
        using (var denied = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, PanelPlanForm(a, plan)))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(before, await PanelPlanDigestAsync(host));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelRatePlanHttpSurchargeSuggestionExplicitAdvanceAndStandardRemainSeparate()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "plan-standard"); var plan = await PanelPlanAsync(host, a, false);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.RatePlans.SingleAsync()).AdjustmentPercent = 5; await db.SaveChangesAsync();
        }
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        var standard = await JsonAsync(owner, PanelQuoteUrl(a.Room, null));
        Assert.Equal(384m, standard.GetProperty("totalPrice").GetDecimal()); Assert.Equal(System.Text.Json.JsonValueKind.Null, standard.GetProperty("ratePlanName").ValueKind);
        var surcharge = await JsonAsync(owner, PanelQuoteUrl(a.Room, plan));
        Assert.Equal(404m, surcharge.GetProperty("totalPrice").GetDecimal());
        var form = PanelPlanForm(a, plan); form["TotalPrice"] = "404.00"; form["PaidAmount"] = "20.25";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, form)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        form = PanelPlanForm(a, null); form["CheckInDate"] = Day.AddDays(10).ToString("yyyy-MM-dd");
        form["CheckOutDate"] = Day.AddDays(12).ToString("yyyy-MM-dd");
        using (var saved = await IsolatedSaasHost.PostAsync(owner, PanelCreatePath, PanelCreatePath, form)) Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var rows = await db.Reservations.OrderBy(r => r.CheckInDate).ToListAsync();
            Assert.Equal(2, rows.Count); Assert.Equal(404m, rows[0].TotalPrice); Assert.Equal(20.25m, rows[0].PaidAmount);
            Assert.Equal(20.25m, (await db.PaymentEntries.SingleAsync()).Amount); Assert.Equal(rows[0].Id, (await db.PaymentEntries.SingleAsync()).ReservationId);
            Assert.Equal(123.45m, rows[1].TotalPrice); Assert.Equal(0, rows[1].PaidAmount);
            Assert.Null(rows[1].RatePlanName); Assert.Null(rows[1].CancellationPolicyText); Assert.False(rows[1].NonRefundable);
            Assert.Empty(await db.Payments.ToListAsync());
        }
    }

    private static string PanelQuoteUrl(int room, int? plan) =>
        $"/Admin/ReservationManagement/CalculatePrice?roomId={room}&checkIn={Day:yyyy-MM-dd}&checkOut={Day.AddDays(2):yyyy-MM-dd}&guestCount=2&childAges=9" + (plan.HasValue ? $"&ratePlanId={plan}" : "");
    private static Dictionary<string, string> PanelPlanForm(Hotel hotel, int? plan) => new()
    {
        ["RoomId"] = hotel.Room.ToString(), ["CheckInDate"] = Day.ToString("yyyy-MM-dd"), ["CheckOutDate"] = Day.AddDays(2).ToString("yyyy-MM-dd"),
        ["GuestName"] = "Panel plan guest", ["GuestCount"] = "2", ["ChildCount"] = "1", ["ChildAges"] = "9",
        ["Source"] = ReservationSources.Direct, ["PaymentMethod"] = PaymentMethods.Cash, ["Status"] = ((int)ReservationStatus.Confirmed).ToString(),
        ["Currency"] = "TL", ["TotalPrice"] = "123.45", ["PaidAmount"] = "0", ["RatePlanId"] = plan?.ToString() ?? ""
    };
    private static async Task<int> PanelPlanAsync(IsolatedSaasHost host, Hotel hotel, bool nonRefundable)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var room = await db.Rooms.SingleAsync(r => r.Id == hotel.Room);
        room.BasePrice = 166.5m; room.MaxChildren = 2;
        await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(ChildPolicy.BandsKey, "6:free;11:fixed:25.5");
        var plan = new RatePlan { Name = "Plan " + hotel.Host.Split('.')[0] + " <script>plan</script>", AdjustmentPercent = -10, NonRefundable = nonRefundable, IsActive = true };
        db.RatePlans.Add(plan); db.CancellationPolicies.Add(new() { Name = "Panel season", StartDate = Day.AddDays(-1), EndDate = Day.AddDays(4),
            FreeCancellationDays = 7, PrepaymentNights = 1, IsActive = true });
        await db.SaveChangesAsync(); return plan.Id;
    }
    private static async Task<string> PanelPlanDigestAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return System.Text.Json.JsonSerializer.Serialize(new {
            Rows = await db.Reservations.IgnoreQueryFilters().OrderBy(r => r.Id).Select(r => new { r.Id, r.TenantId, r.TotalPrice, r.PaidAmount, r.RatePlanName, r.NonRefundable, r.UpdatedAt }).ToListAsync(),
            Ledger = await db.PaymentEntries.IgnoreQueryFilters().CountAsync(), Payments = await db.Payments.IgnoreQueryFilters().CountAsync()
        });
    }
}
