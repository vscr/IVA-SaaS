using System.Data;
using System.Globalization;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class ReportService(ApplicationDbContext context, ISiteSettingService settingService, ILookupService? lookups = null)
    : IReportService
{
    private readonly ILookupService _lookups = lookups ?? new LookupService(context);

    public async Task<ReportDto> GetReportAsync(int? year, int? roomId)
    {
        if (year is < 1 or > 9999) throw new ArgumentOutOfRangeException(nameof(year));
        var from = year.HasValue ? new DateTime(year.Value, 1, 1) : DateTime.MinValue;
        var to = year.HasValue ? YearEnd(year.Value) : DateTime.MaxValue;
        var culture = CultureInfo.GetCultureInfo("tr-TR");
        bool InPeriod(DateTime date) => date.Date >= from && date.Date < to;

        // One PostgreSQL snapshot for all totals, without locking business writers.
        await using var snapshot = context.Database.IsRelational() && context.Database.CurrentTransaction == null
            ? await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead) : null;
        if (snapshot != null) await context.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");

        var reservations = context.Reservations.AsNoTracking();
        var roomsQuery = context.Rooms.AsNoTracking();
        if (roomId.HasValue)
        {
            reservations = reservations.Where(r => r.RoomId == roomId.Value);
            roomsQuery = roomsQuery.Where(r => r.Id == roomId.Value);
        }
        if (year.HasValue)
            reservations = reservations.Where(r => r.CheckInDate < to
                && (r.CheckInDate >= from || r.CheckOutDate > from));
        var scoped = await reservations.Select(r => new ReportStay(r.Id, r.RoomId, r.CheckInDate, r.CheckOutDate,
            r.TotalPrice, r.PaidAmount, r.InvoiceIssued, r.Source, r.Status, r.Currency)).ToListAsync();
        var rooms = await roomsQuery.Select(r => new { r.Id, r.RoomCode, r.Name, r.IsActive }).ToListAsync();
        var expenseQuery = context.Expenses.AsNoTracking();
        if (year.HasValue) expenseQuery = expenseQuery.Where(e => e.Date >= from && e.Date < to);
        var expenses = await expenseQuery.Select(e => new { e.Date, e.Amount, Category = e.Category.Name }).ToListAsync();

        // SaaS retains Opening entries: neither those nor their reversal represent cash movement.
        var cashEntries = context.PaymentEntries.AsNoTracking()
            .Where(e => e.Kind != PaymentEntryKind.Opening)
            .Where(e => e.Kind != PaymentEntryKind.Reversal
                || !context.PaymentEntries.Any(o => o.Id == e.ReversesEntryId && o.Kind == PaymentEntryKind.Opening));
        var ledgerQuery = cashEntries;
        if (roomId.HasValue) ledgerQuery = ledgerQuery.Where(e => e.Reservation.RoomId == roomId.Value);
        if (year.HasValue) ledgerQuery = ledgerQuery.Where(e => e.Date >= from && e.Date < to);
        var payments = await ledgerQuery.Select(e => new ReportPayment(e.ReservationId, e.Reservation.RoomId,
            e.Date, e.Amount, e.Reservation.Currency)).ToListAsync();
        // PaymentEntry.Amount is already TRY, including provider FX payments credited at the
        // frozen settlement rate. The reservation's price currency must not filter TRY cash.
        var ledger = payments;

        // Hotel-wide year selector: intermediate stay years, expense-only and cash-only years too.
        var calendar = await context.Reservations.AsNoTracking()
            .Select(r => new { r.CheckInDate, r.CheckOutDate, r.Status }).ToListAsync();
        var years = new HashSet<int>();
        foreach (var stay in calendar)
        {
            var lastYear = ReservationStatusRules.HoldsRoom(stay.Status) && stay.CheckOutDate.Date > stay.CheckInDate.Date
                ? stay.CheckOutDate.AddDays(-1).Year : stay.CheckInDate.Year;
            for (var y = stay.CheckInDate.Year; y <= lastYear; y++) years.Add(y);
        }
        years.UnionWith(await context.Expenses.Select(e => e.Date.Year).Distinct().ToListAsync());
        years.UnionWith(await cashEntries.Select(e => e.Date.Year).Distinct().ToListAsync());
        if (years.Count == 0) years.Add(DateTime.Today.Year);
        var availableYears = years.OrderByDescending(y => y).ToList();
        var stays = scoped.Where(r => r.IsStay).ToList();
        var moneyStays = stays.Where(r => IsTry(r.Currency)).ToList();
        var noShows = scoped.Where(r => r.Status == ReservationStatus.NoShow && InPeriod(r.CheckInDate)).ToList();
        var cancels = scoped.Where(r => r.Status == ReservationStatus.Cancelled && InPeriod(r.CheckInDate)).ToList();
        var arrivals = stays.Count(r => InPeriod(r.CheckInDate));
        var activeRoomIds = rooms.Where(r => r.IsActive).Select(r => r.Id).ToHashSet();
        var occupancyStays = stays.Where(r => activeRoomIds.Contains(r.RoomId)).ToList();
        var occupancyNights = occupancyStays.Sum(r => NightsIn(r, from, to));
        var adrStays = occupancyStays.Where(r => IsTry(r.Currency)).ToList();
        var adrNights = adrStays.Sum(r => NightsIn(r, from, to));
        var activeRevenue = adrStays.Sum(r => RevenueIn(r, from, to));
        var periodDays = year.HasValue ? DaysOf(year.Value) : years.Sum(DaysOf);
        var roomDays = (long)activeRoomIds.Count * periodDays;
        var dto = new ReportDto
        {
            Year = year, RoomId = roomId, AvailableYears = availableYears,
            YearlyNoShowCount = noShows.Count,
            YearlyNoShowAmount = noShows.Where(r => IsTry(r.Currency)).Sum(r => r.PaidAmount),
            YearlyCancelledCount = cancels.Count,
            YearlyCancelledAmount = cancels.Where(r => IsTry(r.Currency)).Sum(r => r.PaidAmount),
            YearlyRevenue = scoped.Sum(r => RevenueIn(r, from, to)),
            YearlyPaidAmount = ledger.Sum(e => e.Amount), YearlyExpense = expenses.Sum(e => e.Amount),
            YearlyReservationCount = arrivals, YearlyNightCount = stays.Sum(r => NightsIn(r, from, to)),
            YearlyOccupancyRate = Percent(occupancyNights, roomDays),
            Adr = adrNights > 0 ? Math.Round(activeRevenue / adrNights, 2) : 0,
            // One overpaid booking must not erase another booking's outstanding balance.
            OutstandingAmount = moneyStays.Sum(r => StayRevenue.Share(r.CheckInDate, r.CheckOutDate,
                Math.Max(0, r.TotalPrice - r.PaidAmount), from, to)),
            ForeignCurrencyReservationCount = scoped.Where(r => !IsTry(r.Currency)
                    && (r.IsStay || InPeriod(r.CheckInDate))).Select(r => r.Id)
                .Union(payments.Where(e => !IsTry(e.Currency)).Select(e => e.ReservationId)).Count(),
            DirectReservationRate = Percent(stays.Count(r => InPeriod(r.CheckInDate) && r.Source == ReservationSources.Direct), arrivals)
        };
        dto.YearlyNet = dto.YearlyPaidAmount - dto.YearlyExpense;
        dto.YearlyNetExpected = dto.YearlyRevenue - dto.YearlyExpense;
        dto.CollectionRate = dto.YearlyRevenue > 0 ? Percent(dto.YearlyPaidAmount, dto.YearlyRevenue) : 0;
        dto.AverageReservationValue = moneyStays.Count > 0
            ? Math.Round(moneyStays.Sum(r => RevenueIn(r, from, to)) / moneyStays.Count, 2) : 0;
        dto.AveragePaidAmount = moneyStays.Count > 0
            ? Math.Round(moneyStays.Sum(r => StayRevenue.Share(r.CheckInDate, r.CheckOutDate, r.PaidAmount, from, to)) / moneyStays.Count, 2) : 0;
        var moneyNights = moneyStays.Sum(r => NightsIn(r, from, to));
        dto.AverageNightlyRevenue = moneyNights > 0
            ? Math.Round(moneyStays.Sum(r => RevenueIn(r, from, to)) / moneyNights, 2) : 0;
        dto.AverageStayLength = stays.Count > 0 ? Math.Round((double)dto.YearlyNightCount / stays.Count, 1) : 0;
        var invoiced = scoped.Where(r => r.InvoiceIssued && r.Status != ReservationStatus.Cancelled && InPeriod(r.CheckInDate)).ToList();
        dto.YearlyInvoicedCount = invoiced.Count;
        dto.YearlyInvoicedAmount = invoiced.Where(r => IsTry(r.Currency)).Sum(r => r.TotalPrice);
        var settings = await settingService.GetAllAsync();
        if (decimal.TryParse(settings.GetValueOrDefault("exchange_rate_usd"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var usdRate) && usdRate > 0 && usdRate <= 100)
        {
            dto.UsdRate = usdRate;
            dto.YearlyRevenueUsd = Math.Round(dto.YearlyRevenue * usdRate, 2);
            dto.YearlyPaidAmountUsd = Math.Round(dto.YearlyPaidAmount * usdRate, 2);
            dto.YearlyExpenseUsd = Math.Round(dto.YearlyExpense * usdRate, 2);
            dto.YearlyNetUsd = Math.Round(dto.YearlyNet * usdRate, 2);
            dto.YearlyNetExpectedUsd = Math.Round(dto.YearlyNetExpected * usdRate, 2);
        }
        MonthlyReportRow Row(int key, string name, DateTime start, DateTime end)
        {
            var paid = ledger.Where(e => e.Date.Date >= start && e.Date.Date < end).Sum(e => e.Amount);
            var expense = expenses.Where(e => e.Date.Date >= start && e.Date.Date < end).Sum(e => e.Amount);
            return new MonthlyReportRow
            {
                Month = key, MonthName = name, Revenue = scoped.Sum(r => RevenueIn(r, start, end)),
                PaidAmount = paid, Expense = expense, Net = paid - expense,
                ReservationCount = stays.Count(r => r.CheckInDate.Date >= start && r.CheckInDate.Date < end),
                NightCount = stays.Sum(r => NightsIn(r, start, end))
            };
        }
        dto.MonthlyData = year.HasValue
            ? Enumerable.Range(1, 12).Select(m => Row(m, culture.DateTimeFormat.GetMonthName(m),
                new DateTime(year.Value, m, 1), MonthEnd(year.Value, m))).ToList()
            : availableYears.OrderBy(y => y).Select(y => Row(y, y.ToString(CultureInfo.InvariantCulture),
                new DateTime(y, 1, 1), YearEnd(y))).ToList();
        dto.RoomData = rooms.Where(room => room.IsActive || scoped.Any(r => r.RoomId == room.Id)
                || ledger.Any(e => e.RoomId == room.Id)).Select(room =>
        {
            var bookings = scoped.Where(r => r.RoomId == room.Id).ToList();
            var nights = bookings.Sum(r => NightsIn(r, from, to));
            var tlNights = bookings.Where(r => IsTry(r.Currency)).Sum(r => NightsIn(r, from, to));
            return new RoomReportRow
            {
                RoomCode = room.RoomCode, RoomName = room.Name, IsActive = room.IsActive,
                Revenue = bookings.Sum(r => RevenueIn(r, from, to)),
                PaidAmount = ledger.Where(e => e.RoomId == room.Id).Sum(e => e.Amount),
                ReservationCount = bookings.Count(r => r.IsStay && InPeriod(r.CheckInDate)), NightCount = nights,
                AvgPerNight = tlNights > 0 ? Math.Round(bookings.Where(r => r.IsStay).Sum(r => RevenueIn(r, from, to)) / tlNights, 2) : 0,
                OccupancyRate = room.IsActive ? Percent(nights, periodDays) : 0
            };
        }).OrderByDescending(r => r.Revenue).ThenBy(r => r.RoomCode).ToList();
        var sourceNames = await _lookups.GetNamesAsync(LookupKind.ReservationSource);
        dto.SourceData = scoped.GroupBy(r => r.Source).Select(g =>
        {
            var count = g.Count(r => r.IsStay && InPeriod(r.CheckInDate));
            var tlCount = g.Count(r => r.IsStay && IsTry(r.Currency) && InPeriod(r.CheckInDate));
            var revenue = g.Sum(r => RevenueIn(r, from, to));
            return new SourceReportRow { Source = sourceNames[g.Key], Count = count, Revenue = revenue,
                Percentage = Percent(count, arrivals), AvgRevenue = tlCount > 0 ? Math.Round(revenue / tlCount, 2) : 0 };
        }).Where(r => r.Count > 0 || r.Revenue != 0).OrderByDescending(r => r.Count).ToList();
        dto.ExpenseCategoryData = expenses.GroupBy(e => e.Category).Select(g => new ExpenseCategoryRow
        {
            Category = g.Key, Count = g.Count(), Amount = g.Sum(e => e.Amount),
            Percentage = dto.YearlyExpense > 0 ? Percent(g.Sum(e => e.Amount), dto.YearlyExpense) : 0
        }).OrderByDescending(e => e.Amount).ToList();
        var summerYears = year.HasValue ? new List<int> { year.Value } : availableYears;
        dto.SummerOccupancyRate = Percent(summerYears.Sum(y => occupancyStays.Sum(r => NightsIn(r,
            new DateTime(y, 6, 1), new DateTime(y, 9, 1)))), (long)summerYears.Count * 92 * activeRoomIds.Count);
        if (year.HasValue)
            dto.OccupancyData = Enumerable.Range(1, 12).Select(m =>
            {
                var days = activeRoomIds.Count * DateTime.DaysInMonth(year.Value, m);
                var occupied = occupancyStays.Sum(r => NightsIn(r, new DateTime(year.Value, m, 1), MonthEnd(year.Value, m)));
                return new OccupancyRow { Month = m, MonthName = culture.DateTimeFormat.GetAbbreviatedMonthName(m),
                    TotalRoomDays = days, OccupiedDays = occupied, Rate = Percent(occupied, days) };
            }).ToList();
        dto.BestRoomName = dto.RoomData.FirstOrDefault(r => r.Revenue != 0)?.RoomName ?? "-";
        dto.BestSourceName = dto.SourceData.FirstOrDefault()?.Source ?? "-";
        if (snapshot != null) await snapshot.CommitAsync();
        return dto;
    }

    private static bool IsTry(string currency) => currency is "TL" or "TRY";
    private static int DaysOf(int year) => DateTime.IsLeapYear(year) ? 366 : 365;
    private static DateTime YearEnd(int year) => year == 9999 ? DateTime.MaxValue : new DateTime(year + 1, 1, 1);
    private static DateTime MonthEnd(int year, int month) => month == 12 ? YearEnd(year) : new DateTime(year, month + 1, 1);
    private static double Percent(decimal value, decimal total) => total > 0 ? Math.Round((double)(value / total) * 100, 1) : 0;
    private static int NightsIn(ReportStay stay, DateTime from, DateTime to) => stay.IsStay
        ? StayRevenue.Nights(stay.CheckInDate, stay.CheckOutDate, from, to) : 0;
    private static decimal RevenueIn(ReportStay stay, DateTime from, DateTime to) => !IsTry(stay.Currency) ? 0
        : stay.IsStay ? StayRevenue.Share(stay.CheckInDate, stay.CheckOutDate, stay.TotalPrice, from, to)
        : stay.CheckInDate.Date >= from && stay.CheckInDate.Date < to ? stay.PaidAmount : 0;
    private sealed record ReportStay(int Id, int RoomId, DateTime CheckInDate, DateTime CheckOutDate,
        decimal TotalPrice, decimal PaidAmount, bool InvoiceIssued, string Source, ReservationStatus Status, string Currency)
    {
        public bool IsStay => ReservationStatusRules.HoldsRoom(Status);
    }
    private sealed record ReportPayment(int ReservationId, int RoomId, DateTime Date, decimal Amount, string Currency);
}
