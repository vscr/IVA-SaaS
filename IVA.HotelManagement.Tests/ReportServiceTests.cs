using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ReportServiceTests
{
    [Theory]
    [InlineData(2023, 12, 30, 2024, 1, 3, "100.01")]
    [InlineData(2024, 2, 28, 2024, 3, 2, "10.00")]
    [InlineData(2026, 1, 31, 2026, 4, 2, "0.01")]
    public void NightAllocationPreservesCentsAcrossEveryMonth(int y, int m, int d, int ey, int em, int ed, string amount)
    {
        var start = new DateTime(y, m, d, 15, 0, 0);
        var end = new DateTime(ey, em, ed, 11, 0, 0);
        var total = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture);
        decimal sum = 0; var nights = 0;
        for (var month = new DateTime(y, m, 1); month <= end; month = month.AddMonths(1))
        {
            sum += StayRevenue.Share(start, end, total, month, month.AddMonths(1));
            nights += StayRevenue.Nights(start, end, month, month.AddMonths(1));
        }
        Assert.Equal(total, sum);
        Assert.Equal((end.Date - start.Date).Days, nights);
        Assert.Equal(total, StayRevenue.Share(start, end, total, DateTime.MinValue, DateTime.MaxValue));
        Assert.Equal(0, StayRevenue.Share(start, end, total, end, start));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ZeroOrInvalidNightSpanBelongsOnlyToArrivalDay(int checkoutOffset)
    {
        var arrival = new DateTime(2026, 7, 1);
        Assert.Equal(12.34m, StayRevenue.Share(arrival, arrival.AddDays(checkoutOffset), 12.34m, arrival, arrival.AddDays(1)));
        Assert.Equal(0, StayRevenue.Share(arrival, arrival.AddDays(checkoutOffset), 12.34m, arrival.AddDays(1), arrival.AddDays(2)));
        Assert.Equal(0, StayRevenue.Nights(arrival, arrival.AddDays(checkoutOffset), arrival, arrival.AddDays(2)));
    }

    [Theory]
    [InlineData("periods")]
    [InlineData("cash")]
    [InlineData("rooms")]
    [InlineData("years")]
    [InlineData("currencies")]
    [InlineData("balances")]
    [InlineData("empty")]
    public Task MemoryScenarios(string scenario) => Scenario(scenario, false);

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("periods")]
    [InlineData("cash")]
    [InlineData("rooms")]
    [InlineData("years")]
    [InlineData("currencies")]
    [InlineData("balances")]
    [InlineData("empty")]
    public Task PostgresScenarios(string scenario) => Scenario(scenario, true);

    private static async Task Scenario(string scenario, bool sql)
    {
        await using var fixture = await Fixture.Create(sql);
        var db = fixture.Db;
        var room = await fixture.Room("101");
        var report = new ReportService(db, new SiteSettingService(db));
        switch (scenario)
        {
            case "periods":
            {
                var stay = await fixture.Book(room, new(2025, 12, 30), new(2026, 1, 3), 100.01m, 20);
                stay.InvoiceIssued = true;
                var cancel = await fixture.Book(room, new(2026, 1, 5), new(2026, 1, 7), 200, 17, ReservationStatus.Cancelled);
                cancel.InvoiceIssued = true;
                var noShow = await fixture.Book(room, new(2026, 1, 8), new(2026, 1, 10), 300, 7, ReservationStatus.NoShow);
                noShow.InvoiceIssued = true;
                await db.SaveChangesAsync();
                var first = await report.GetReportAsync(2025, null);
                var next = await report.GetReportAsync(2026, null);
                var all = await report.GetReportAsync(null, null);
                Assert.Equal(50.01m, first.YearlyRevenue);
                Assert.Equal(74m, next.YearlyRevenue);
                Assert.Equal(124.01m, all.YearlyRevenue);
                Assert.Equal((1, 2), (first.YearlyReservationCount, first.YearlyNightCount));
                Assert.Equal((0, 2), (next.YearlyReservationCount, next.YearlyNightCount));
                Assert.Equal((1, 17m, 1, 7m), (next.YearlyCancelledCount, next.YearlyCancelledAmount, next.YearlyNoShowCount, next.YearlyNoShowAmount));
                Assert.Equal((1, 300m), (next.YearlyInvoicedCount, next.YearlyInvoicedAmount));
                Assert.Equal(40m, next.OutstandingAmount);
                Assert.Equal(0m, next.YearlyPaidAmount); // PaidAmount is not a cash movement.
                Assert.Equal(25m, next.Adr);
                Assert.Equal(74m, next.MonthlyData[0].Revenue);
                Assert.Equal(next.YearlyRevenue, next.MonthlyData.Sum(r => r.Revenue));
                Assert.Equal(next.YearlyRevenue, next.RoomData.Sum(r => r.Revenue));
                Assert.Equal(next.YearlyRevenue, next.SourceData.Sum(r => r.Revenue));
                Assert.Equal(all.YearlyRevenue, all.MonthlyData.Sum(r => r.Revenue));
                break;
            }
            case "cash":
            {
                var future = await fixture.Book(room, new(2030, 1, 1), new(2030, 1, 3), 1000, 999);
                var opening = await fixture.Entry(future, new(2025, 1, 1), 500, PaymentEntryKind.Opening);
                await fixture.Entry(future, new(2026, 1, 1), -500, PaymentEntryKind.Reversal, opening.Id);
                var collection = await fixture.Entry(future, new(2026, 1, 1), 300);
                await fixture.Entry(future, new(2026, 2, 1), -40, PaymentEntryKind.Refund);
                await fixture.Entry(future, new(2026, 2, 2), -10, PaymentEntryKind.Reversal, collection.Id);
                await fixture.Entry(future, new(2031, 1, 1), 70);
                await fixture.Expense(new(2026, 2, 1), 25);
                var result = await report.GetReportAsync(2026, null);
                Assert.Equal((0m, 250m, 25m, 225m), (result.YearlyRevenue, result.YearlyPaidAmount, result.YearlyExpense, result.YearlyNet));
                Assert.Equal(300m, result.MonthlyData[0].PaidAmount);
                Assert.Equal((-50m, -75m), (result.MonthlyData[1].PaidAmount, result.MonthlyData[1].Net));
                Assert.Equal(250m, Assert.Single(result.RoomData).PaidAmount);
                var cash = await new CashReportService(db).GetAsync(new(2026, 1, 1), new(2026, 12, 31));
                Assert.Equal(cash.Net, result.YearlyPaidAmount);
                Assert.Equal(cash.NetAfterExpenses, result.YearlyNet);
                Assert.Equal(result.YearlyPaidAmount, result.MonthlyData.Sum(r => r.PaidAmount));
                Assert.Equal(result.YearlyNet, result.MonthlyData.Sum(r => r.Net));
                break;
            }
            case "rooms":
            {
                var second = await fixture.Room("102");
                var inactive = await fixture.Room("103", false);
                await fixture.Book(room, new(2026, 7, 1), new(2026, 7, 11), 1000, 100);
                await fixture.Book(second, new(2026, 7, 1), new(2026, 7, 3), 900);
                var historic = await fixture.Book(inactive, new(2026, 7, 1), new(2026, 7, 6), 500);
                await fixture.Entry(historic, new(2026, 7, 1), 77);
                await fixture.Expense(new(2026, 7, 1), 150);
                var all = await report.GetReportAsync(2026, null);
                Assert.Equal((2400m, 17, 3), (all.YearlyRevenue, all.YearlyNightCount, all.RoomData.Count));
                Assert.Equal(Math.Round(12d / 730 * 100, 1), all.YearlyOccupancyRate);
                Assert.Equal(all.YearlyRevenue, all.RoomData.Sum(r => r.Revenue));
                var only = await report.GetReportAsync(2026, room.Id);
                Assert.Equal(1000m, only.YearlyRevenue);
                Assert.Equal(Math.Round(10d / 365 * 100, 1), only.YearlyOccupancyRate);
                Assert.Equal(100m, only.Adr);
                Assert.Equal(31, only.OccupancyData[6].TotalRoomDays);
                Assert.Single(only.RoomData);
                Assert.Equal(150m, only.YearlyExpense); // No invented room expense allocation.
                var old = await report.GetReportAsync(2026, inactive.Id);
                Assert.Equal((500m, 77m, 0d, 0m), (old.YearlyRevenue, old.YearlyPaidAmount, old.YearlyOccupancyRate, old.Adr));
                Assert.False(Assert.Single(old.RoomData).IsActive);
                var foreign = await report.GetReportAsync(2026, fixture.OtherRoomId);
                Assert.Empty(foreign.RoomData);
                Assert.Equal((0m, 0m, 0), (foreign.YearlyRevenue, foreign.YearlyPaidAmount, foreign.YearlyNightCount));
                break;
            }
            case "years":
            {
                var stay = await fixture.Book(room, new(2023, 12, 31), new(2025, 1, 2), 100);
                await fixture.Entry(stay, new(2027, 1, 1), 30);
                await fixture.Expense(new(2028, 1, 1), 50);
                var opening = await fixture.Entry(stay, new(2029, 1, 1), 20, PaymentEntryKind.Opening);
                await fixture.Entry(stay, new(2030, 1, 1), -20, PaymentEntryKind.Reversal, opening.Id);
                var all = await report.GetReportAsync(null, null);
                Assert.Equal(new[] { 2028, 2027, 2025, 2024, 2023 }, all.AvailableYears);
                Assert.Equal(new[] { 2023, 2024, 2025, 2027, 2028 }, all.MonthlyData.Select(r => r.Month));
                Assert.Equal((100m, 30m, 50m), (all.MonthlyData.Sum(r => r.Revenue), all.MonthlyData.Sum(r => r.PaidAmount), all.MonthlyData.Sum(r => r.Expense)));
                var leap = await report.GetReportAsync(2024, null);
                Assert.Equal((0, 366, 100d), (leap.YearlyReservationCount, leap.YearlyNightCount, leap.YearlyOccupancyRate));
                break;
            }
            case "currencies":
            {
                var tl = await fixture.Book(room, new(2026, 3, 1), new(2026, 3, 3), 100);
                await fixture.Entry(tl, new(2026, 3, 1), 10);
                var usd = await fixture.Book(room, new(2026, 3, 3), new(2026, 3, 5), 200, 20, currency: "USD");
                await fixture.Entry(usd, new(2026, 3, 3), 20);
                await fixture.Book(room, new(2026, 3, 5), new(2026, 3, 7), 300, 30, ReservationStatus.NoShow, "EUR");
                var result = await report.GetReportAsync(2026, null);
                Assert.Equal((100m, 30m, 2, 4, 2), (result.YearlyRevenue, result.YearlyPaidAmount, result.YearlyReservationCount, result.YearlyNightCount, result.ForeignCurrencyReservationCount));
                Assert.Equal(result.YearlyPaidAmount, (await new CashReportService(db).GetAsync(new(2026, 1, 1), new(2026, 12, 31))).Net);
                Assert.Equal(0m, result.YearlyNoShowAmount);
                Assert.Equal(50m, result.Adr);
                Assert.Equal(50m, Assert.Single(result.RoomData).AvgPerNight);
                Assert.Equal(100m, Assert.Single(result.SourceData).AvgRevenue);
                Assert.Equal(Math.Round(4d / 365 * 100, 1), result.YearlyOccupancyRate);
                break;
            }
            case "balances":
            {
                var unpaid = await fixture.Book(room, new(2026, 4, 1), new(2026, 4, 3), 100);
                await fixture.Book(room, new(2026, 4, 3), new(2026, 4, 5), 100, 150);
                await fixture.Entry(unpaid, new(2026, 4, 1), 300);
                var result = await report.GetReportAsync(2026, null);
                Assert.Equal(100m, result.OutstandingAmount);
                Assert.Equal(150d, result.CollectionRate); // Cash and earned revenue use different dates.
                break;
            }
            case "empty":
            {
                foreach (var invalid in new[] { -1, 0, 10000 })
                    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => report.GetReportAsync(invalid, null));
                foreach (var valid in new[] { 1, 2032, 9999 })
                {
                    var empty = await report.GetReportAsync(valid, null);
                    Assert.Equal((0m, 0m, 0d, 0m), (empty.YearlyRevenue, empty.YearlyPaidAmount, empty.YearlyOccupancyRate, empty.Adr));
                    Assert.Equal(12, empty.MonthlyData.Count);
                }
                break;
            }
        }
        // Every scenario includes a populated foreign tenant. Even the year selector must stay scoped.
        var final = await report.GetReportAsync(null, null);
        Assert.DoesNotContain(2069, final.AvailableYears);
        Assert.DoesNotContain(final.RoomData, r => r.RoomCode == "OTHER");
        Assert.Null(db.Database.CurrentTransaction);
        Assert.False(db.ChangeTracker.HasChanges());
        await using var other = new ApplicationDbContext(fixture.Options, new Scope(fixture.OtherTenantId));
        Assert.Equal(999999m, (await other.Reservations.SingleAsync()).TotalPrice);
        Assert.Equal(999999m, await other.PaymentEntries.SumAsync(e => e.Amount));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public DbContextOptions<ApplicationDbContext> Options { get; private init; } = null!;
        public ApplicationDbContext Db { get; private init; } = null!;
        public Guid OtherTenantId { get; private init; }
        public int OtherRoomId { get; private set; }
        public static async Task<Fixture> Create(bool sql)
        {
            var name = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
            var options = sql ? new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(
                $"Host=localhost;Database={name};Username=postgres;Password=postgres").Options
                : new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(name).Options;
            var own = Guid.NewGuid(); var other = Guid.NewGuid();
            await using (var platform = new ApplicationDbContext(options))
            {
                if (sql) await platform.Database.MigrateAsync();
                platform.Tenants.AddRange(new Tenant { Id = own, Slug = "report-a", Name = "Report A" },
                    new Tenant { Id = other, Slug = "report-b", Name = "Report B" });
                await platform.SaveChangesAsync();
            }
            var fixture = new Fixture { Options = options, Db = new(options, new Scope(own)), OtherTenantId = other };
            await using var otherDb = new ApplicationDbContext(options, new Scope(other));
            var room = new Room { RoomCode = "OTHER", Name = "Other", IsActive = true };
            otherDb.Rooms.Add(room); await otherDb.SaveChangesAsync(); fixture.OtherRoomId = room.Id;
            var booking = new Reservation { RoomId = room.Id, GuestName = "Synthetic other", GuestCount = 1,
                CheckInDate = new(2069, 1, 1), CheckOutDate = new(2069, 1, 3), TotalPrice = 999999, Status = ReservationStatus.Confirmed };
            otherDb.Reservations.Add(booking); await otherDb.SaveChangesAsync();
            otherDb.PaymentEntries.Add(new PaymentEntry { ReservationId = booking.Id, Date = new(2069, 1, 1), Amount = 999999 });
            await otherDb.SaveChangesAsync();
            return fixture;
        }
        public async Task<Room> Room(string code, bool active = true)
        {
            var room = new Room { RoomCode = code, Name = code, IsActive = active };
            Db.Rooms.Add(room); await Db.SaveChangesAsync(); return room;
        }
        public async Task<Reservation> Book(Room room, DateTime start, DateTime end, decimal total, decimal paid = 0,
            ReservationStatus status = ReservationStatus.Confirmed, string currency = "TL")
        {
            var row = new Reservation { RoomId = room.Id, CheckInDate = start, CheckOutDate = end, TotalPrice = total,
                PaidAmount = paid, Status = status, Currency = currency, GuestName = "Synthetic report", GuestCount = 1 };
            Db.Reservations.Add(row); await Db.SaveChangesAsync(); return row;
        }
        public async Task<PaymentEntry> Entry(Reservation reservation, DateTime date, decimal amount,
            PaymentEntryKind kind = PaymentEntryKind.Collection, int? reverses = null)
        {
            var row = new PaymentEntry { ReservationId = reservation.Id, Date = date, Amount = amount,
                Kind = kind, ReversesEntryId = reverses };
            Db.PaymentEntries.Add(row); await Db.SaveChangesAsync(); return row;
        }
        public async Task Expense(DateTime date, decimal amount)
        {
            var category = new ExpenseCategory { Name = "Report expense" };
            Db.ExpenseCategories.Add(category); await Db.SaveChangesAsync();
            Db.Expenses.Add(new Expense { Date = date, Amount = amount, ExpenseCategoryId = category.Id, Description = "Synthetic expense" });
            await Db.SaveChangesAsync();
        }
        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await using var admin = new ApplicationDbContext(Options);
            await admin.Database.EnsureDeletedAsync();
        }
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "report", "Report");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
