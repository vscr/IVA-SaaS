namespace IVA.HotelManagement.Core.DTOs;

public class ReportDto
{
    // Filtre
    public int? Year { get; set; }
    public int? RoomId { get; set; }
    public List<int> AvailableYears { get; set; } = new();

    // Finans özeti
    public decimal YearlyRevenue { get; set; }
    public decimal YearlyPaidAmount { get; set; }
    public decimal YearlyInvoicedAmount { get; set; }
    public int YearlyInvoicedCount { get; set; }
    public decimal YearlyExpense { get; set; }
    public decimal YearlyNet { get; set; }
    public decimal YearlyNetExpected { get; set; }
    public int YearlyReservationCount { get; set; }
    public int YearlyNoShowCount { get; set; }
    public decimal YearlyNoShowAmount { get; set; }
    public int YearlyCancelledCount { get; set; }
    public decimal YearlyCancelledAmount { get; set; }
    public decimal Adr { get; set; }
    // Foreign stay prices are excluded from TRY revenue; ledger amounts are already TRY.
    public int ForeignCurrencyReservationCount { get; set; }
    public int YearlyNightCount { get; set; }
    public double YearlyOccupancyRate { get; set; }
    public double SummerOccupancyRate { get; set; }

    // Performans KPI
    public decimal OutstandingAmount { get; set; }
    public double CollectionRate { get; set; }
    public decimal AverageReservationValue { get; set; }
    public decimal AveragePaidAmount { get; set; }
    public decimal AverageNightlyRevenue { get; set; }
    public double AverageStayLength { get; set; }
    public double DirectReservationRate { get; set; }
    public string BestRoomName { get; set; } = "-";
    public string BestSourceName { get; set; } = "-";

    // USD
    public decimal YearlyRevenueUsd { get; set; }
    public decimal YearlyPaidAmountUsd { get; set; }
    public decimal YearlyExpenseUsd { get; set; }
    public decimal YearlyNetUsd { get; set; }
    public decimal YearlyNetExpectedUsd { get; set; }
    public decimal UsdRate { get; set; }

    public List<MonthlyReportRow> MonthlyData { get; set; } = new();
    public List<RoomReportRow> RoomData { get; set; } = new();
    public List<SourceReportRow> SourceData { get; set; } = new();
    public List<ExpenseCategoryRow> ExpenseCategoryData { get; set; } = new();
    public List<OccupancyRow> OccupancyData { get; set; } = new();
}

public class MonthlyReportRow
{
    public int Month { get; set; }
    public string MonthName { get; set; } = string.Empty;
    public decimal Revenue { get; set; }
    public decimal PaidAmount { get; set; }
    public decimal Expense { get; set; }
    public decimal Net { get; set; }
    public int ReservationCount { get; set; }
    public int NightCount { get; set; }
}

public class RoomReportRow
{
    public bool IsActive { get; set; }
    public string RoomCode { get; set; } = string.Empty;
    public string RoomName { get; set; } = string.Empty;
    public decimal Revenue { get; set; }
    public decimal PaidAmount { get; set; }
    public int ReservationCount { get; set; }
    public int NightCount { get; set; }
    public decimal AvgPerNight { get; set; }
    public double OccupancyRate { get; set; }
}

public class SourceReportRow
{
    public string Source { get; set; } = string.Empty;
    public int Count { get; set; }
    public decimal Revenue { get; set; }
    public double Percentage { get; set; }
    public decimal AvgRevenue { get; set; }
}

public class ExpenseCategoryRow
{
    public string Category { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public int Count { get; set; }
    public double Percentage { get; set; }
}

public class OccupancyRow
{
    public int Month { get; set; }
    public string MonthName { get; set; } = string.Empty;
    public int TotalRoomDays { get; set; }
    public int OccupiedDays { get; set; }
    public double Rate { get; set; }
}
