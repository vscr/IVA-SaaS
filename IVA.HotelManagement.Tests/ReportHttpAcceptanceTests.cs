using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ReportHttpAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OwnerReportRendersScopedFinancialPeriodsAndRejectsInvalidYearsWithRestrictedRuntimeRole()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await Seed(host, "report-a", "VISIBLE-A", true);
        var b = await Seed(host, "report-b", "HIDDEN-B", false);
        using var anonymous = host.Client(a.Host);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymous.GetAsync("/Admin/Report?year=2026")).StatusCode);
        using var owner = host.Client(a.Host);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using var response = await owner.GetAsync("/Admin/Report?year=2026");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        var text = WebUtility.HtmlDecode(html);
        Assert.Contains("ADR — Ortalama Gecelik Fiyat", text);
        // 16.11.2026 tasarım: gösterge değerleri servisin döndürdüğüyle aynı biçimde (₺ N2 tr-TR, %oran).
        await AssertKpisMatchService(host, a.TenantId, html, 2026, null);
        var hotelYear = TenantTimeZone.NowIn(TenantTimeZone.Default).Year;
        Assert.Contains("data-preset=\"this\" href=\"/Admin/Report?year=" + hotelYear + "\"", html);
        Assert.Contains("data-preset=\"last\" href=\"/Admin/Report?year=" + (hotelYear - 1) + "\"", html);
        Assert.Matches("data-preset=\"all\"[^>]*href=\"/Admin/Report\"", html);
        Assert.Equal(hotelYear == 2026, Regex.IsMatch(html, "rp-preset is-active\" data-preset=\"this\""));
        Assert.DoesNotContain("data-rp-print", html);
        Assert.DoesNotContain("Yazdır / PDF", text);
        Assert.Contains("admin-reports.css", html);
        Assert.DoesNotContain("RevPAR", text);
        Assert.DoesNotContain("Gelir konaklama gecelerine, tahsilat paranın alındığı/iade edildiği güne göre hesaplanır.", text);
        Assert.Contains("dövizli rezervasyonun konaklama fiyatları TL gelirine dahil edilmedi", text);
        Assert.Contains("VISIBLE-A", text);
        Assert.DoesNotContain("HIDDEN-B", text);
        Assert.Contains("<tfoot>", html);
        using var config = JsonDocument.Parse(WebUtility.HtmlDecode(Regex.Match(html, @"data-report-config=""([^""]+)""").Groups[1].Value));
        var monthly = config.RootElement.GetProperty("monthlyData");
        Assert.Equal(12, monthly.GetArrayLength());
        Assert.Equal(74m, monthly[0].GetProperty("revenue").GetDecimal());
        Assert.Equal(36m, monthly[0].GetProperty("paidAmount").GetDecimal());
        Assert.Equal(25m, monthly[0].GetProperty("net").GetDecimal());
        foreach (var invalid in new[] { "0", "10000", "invalid" })
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.GetAsync("/Admin/Report?year=" + invalid)).StatusCode);
        var allYears = await IsolatedSaasHost.PageAsync(owner, "/Admin/Report");
        await AssertKpisMatchService(host, a.TenantId, allYears, null, null);
        Assert.Contains("rp-preset is-active\" data-preset=\"all\"", allYears);
        var roomScoped = await IsolatedSaasHost.PageAsync(owner, "/Admin/Report?year=2026&roomId=" + a.RoomId);
        await AssertKpisMatchService(host, a.TenantId, roomScoped, 2026, a.RoomId);
        Assert.Contains("data-preset=\"last\" href=\"/Admin/Report?year=" + (hotelYear - 1) + "&amp;roomId=" + a.RoomId + "\"", roomScoped);
        var foreign = await IsolatedSaasHost.PageAsync(owner, "/Admin/Report?year=2026&roomId=" + b.RoomId);
        Assert.DoesNotContain("HIDDEN-B", foreign);
        Assert.Contains("Giderler otel genelindedir", WebUtility.HtmlDecode(foreign));
        Assert.DoesNotContain("RevPAR", WebUtility.HtmlDecode(foreign));
        Assert.DoesNotContain("Gelir konaklama gecelerine", WebUtility.HtmlDecode(foreign));
        using var otherOwner = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(otherOwner, b.Email);
        var otherHtml = await IsolatedSaasHost.PageAsync(otherOwner, "/Admin/Report?year=2026");
        Assert.Contains("HIDDEN-B", otherHtml);
        Assert.DoesNotContain("VISIBLE-A", otherHtml);
    }

    // Sayfadaki her data-kpi değeri ReportService sonucunun eski görünümle aynı biçimlenmiş hâli olmalı (sunum değişti, sayı değil).
    private static async Task AssertKpisMatchService(IsolatedSaasHost host, Guid tenantId, string html, int? year, int? roomId)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(tenantId);
        var r = await scope.ServiceProvider.GetRequiredService<IReportService>().GetReportAsync(year, roomId);
        string M(decimal v) => "₺" + v.ToString("N2", MoneyFormat.Culture);
        var expected = new Dictionary<string, string>
        {
            ["revenue"] = M(r.YearlyRevenue), ["occupancy"] = "%" + r.YearlyOccupancyRate, ["summer-occupancy"] = "%" + r.SummerOccupancyRate,
            ["adr"] = M(r.Adr), ["net"] = M(r.YearlyNet), ["net-expected"] = M(r.YearlyNetExpected),
            ["collection-rate"] = "%" + r.CollectionRate, ["paid"] = M(r.YearlyPaidAmount), ["outstanding"] = M(r.OutstandingAmount),
            ["expense"] = M(r.YearlyExpense), ["reservations"] = r.YearlyReservationCount.ToString(), ["nights"] = r.YearlyNightCount.ToString(),
            ["avg-stay"] = r.AverageStayLength + " gece", ["avg-reservation"] = M(r.AverageReservationValue), ["avg-night"] = M(r.AverageNightlyRevenue),
            ["direct-rate"] = "%" + r.DirectReservationRate, ["invoiced"] = M(r.YearlyInvoicedAmount),
            ["best-room"] = r.BestRoomName, ["best-source"] = r.BestSourceName
        };
        foreach (var (key, value) in expected)
        {
            var match = Regex.Match(html, "data-kpi=\"" + key + "\">(?:<span class=\"rp-money-value\">)?([^<]*)<");
            Assert.True(match.Success, key);
            Assert.Equal(value, WebUtility.HtmlDecode(match.Groups[1].Value));
        }
    }

    private static async Task<(string Host, string Email, int RoomId, Guid TenantId)> Seed(IsolatedSaasHost host, string slug, string name, bool populated)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var email = slug + "@example.test";
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(slug, "Synthetic " + slug,
            email, IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { RoomCode = "101", Name = name, IsActive = true, Capacity = 2 };
        db.Rooms.Add(room); await db.SaveChangesAsync();
        if (populated)
        {
            var stay = Booking(room.Id, new(2025, 12, 30), new(2026, 1, 3), 100.01m, 20);
            db.Reservations.AddRange(stay,
                Booking(room.Id, new(2026, 1, 5), new(2026, 1, 7), 200, 17, ReservationStatus.Cancelled),
                Booking(room.Id, new(2026, 1, 8), new(2026, 1, 10), 300, 7, ReservationStatus.NoShow),
                Booking(room.Id, new(2026, 1, 10), new(2026, 1, 12), 200, 0, currency: "USD"));
            await db.SaveChangesAsync();
            db.PaymentEntries.Add(new PaymentEntry { ReservationId = stay.Id, Date = new(2026, 1, 2), Amount = 36 });
            var category = new ExpenseCategory { Name = "Report HTTP" };
            db.ExpenseCategories.Add(category); await db.SaveChangesAsync();
            db.Expenses.Add(new Expense { ExpenseCategoryId = category.Id, Date = new(2026, 1, 2), Amount = 11, Description = "Synthetic" });
            await db.SaveChangesAsync();
        }
        return (domain.Host, email, room.Id, result.Tenant.Id);
    }
    private static Reservation Booking(int room, DateTime from, DateTime to, decimal total, decimal paid,
        ReservationStatus status = ReservationStatus.Confirmed, string currency = "TL") => new()
    {
        RoomId = room, GuestName = "Synthetic", GuestCount = 1, CheckInDate = from, CheckOutDate = to,
        TotalPrice = total, PaidAmount = paid, Status = status, Currency = currency
    };
}
