using ClosedXML.Excel;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage kasa (Faz 6.2). Bkz. <see cref="CashReportDto"/>. Tahsilat defterini (PaymentEntries) okur; gün kapama/sayım yoktur.
/// Bugün ekranındaki kasa kutusu da bu hesabı kullanır. SaaS farkları: gider kategorisi ayrı tablodan; otel ayrımı DbContext filtresiyle gelir.
/// </summary>
public class CashReportService : ICashReportService
{
    private readonly ApplicationDbContext _context;
    private readonly ILookupService _lookups;
    private readonly ITenantContext? _tenant;

    public CashReportService(ApplicationDbContext context, ILookupService? lookups = null, ITenantContext? tenant = null)
    {
        _context = context;
        _lookups = lookups ?? new LookupService(context);
        _tenant = tenant;
    }

    public async Task<CashReportDto> GetAsync(DateTime from, DateTime to, bool includeEntries = true)
    {
        (from, to) = Normalize(from, to);
        var end = to.AddDays(1);

        // "Önceki kayıt" defterden önce alınmış paradır; onu geri almak da kasadan para çıkışı değil, düzeltmedir.
        var rows = await _context.PaymentEntries.AsNoTracking()
            .Where(e => e.Date >= from && e.Date < end && e.Kind != PaymentEntryKind.Opening)
            .Where(e => e.Kind != PaymentEntryKind.Reversal
                        || !_context.PaymentEntries.Any(o => o.Id == e.ReversesEntryId && o.Kind == PaymentEntryKind.Opening))
            .Select(e => new
            {
                e.Id, e.Date, e.CreatedAt, e.Amount, e.Kind, e.Method, e.Note, e.CreatedBy,
                Online = e.PaymentId != null,
                e.ReservationId,
                e.Reservation.GuestName,
                e.Reservation.Room.RoomCode
            })
            .ToListAsync();

        var lookups = await _lookups.GetAsync(LookupKind.PaymentMethod);
        var names = new LookupNames(lookups);
        var order = lookups.Select((item, i) => (item.Code, i)).ToDictionary(x => x.Code, x => x.i);
        string NameOf(string method, bool online) => online ? $"{names[method]} (online)" : names[method];

        var dto = new CashReportDto
        {
            From = from,
            To = to,
            Methods = rows
                .GroupBy(r => (r.Method, r.Online))
                .Select(g => new CashMethodRowDto
                {
                    Method = g.Key.Method,
                    IsOnline = g.Key.Online,
                    Name = NameOf(g.Key.Method, g.Key.Online),
                    In = g.Where(r => r.Amount > 0).Sum(r => r.Amount),
                    Out = g.Where(r => r.Amount < 0).Sum(r => r.Amount)
                })
                .OrderBy(m => order.GetValueOrDefault(m.Method, int.MaxValue))
                .ThenBy(m => m.Name, StringComparer.Create(new System.Globalization.CultureInfo("tr-TR"), true))
                .ThenBy(m => m.IsOnline)
                .ToList()
        };

        var expenses = _context.Expenses.AsNoTracking().Where(e => e.Date >= from && e.Date < end);
        dto.Expenses = await expenses.SumAsync(e => (decimal?)e.Amount) ?? 0m;
        dto.ExpenseCount = await expenses.CountAsync();

        if (includeEntries)
            dto.Entries = rows
                .OrderByDescending(r => r.Date).ThenByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
                .Select(r => new CashEntryRowDto
                {
                    Id = r.Id,
                    Date = r.Date,
                    EnteredAt = TimeZoneInfo.ConvertTimeFromUtc(
                        DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc),
                        TenantTimeZone.Resolve(_tenant?.IsResolved == true ? _tenant.Tenant.TimeZoneId : null)),
                    ReservationId = r.ReservationId,
                    GuestName = r.GuestName,
                    RoomCode = r.RoomCode,
                    Kind = r.Kind,
                    KindName = new PaymentEntryDto { Kind = r.Kind }.KindName,
                    MethodName = NameOf(r.Method, r.Online),
                    IsOnline = r.Online,
                    Amount = r.Amount,
                    Note = r.Note,
                    CreatedBy = r.CreatedBy
                })
                .ToList();

        return dto;
    }

    /// <summary>Saatleri atar, ters aralığı çevirir, en fazla <see cref="ICashReportService.MaxDays"/> gün.</summary>
    public static (DateTime From, DateTime To) Normalize(DateTime from, DateTime to)
    {
        from = from.Date;
        to = to.Date;
        if (to < from) (from, to) = (to, from);
        if ((to - from).TotalDays >= ICashReportService.MaxDays) to = from.AddDays(ICashReportService.MaxDays - 1);
        return (from, to);
    }

    public async Task<byte[]> ExportToExcelAsync(DateTime from, DateTime to)
    {
        var report = await GetAsync(from, to);
        var expenses = await _context.Expenses.AsNoTracking()
            .Where(e => e.Date >= report.From && e.Date < report.To.AddDays(1))
            .OrderBy(e => e.Date).ThenBy(e => e.Id)
            .Select(e => new { e.Date, e.Description, Category = e.Category.Name, e.Amount, e.CreatedBy })
            .ToListAsync();

        using var workbook = BundledDocumentFonts.CreateWorkbook();
        const string money = "#,##0.00 ₺";

        var summary = workbook.Worksheets.Add("Özet");
        summary.Cell(1, 1).Value = "Kasa";
        summary.Cell(1, 1).Style.Font.Bold = true;
        summary.Cell(1, 2).Value = report.IsSingleDay
            ? report.From.ToString("dd.MM.yyyy")
            : $"{report.From:dd.MM.yyyy} – {report.To:dd.MM.yyyy}";
        Header(summary, 3, "Yöntem", "Giren", "İade / geri alma", "Net");
        var row = 4;
        foreach (var m in report.Methods)
        {
            summary.Cell(row, 1).Value = m.Name;
            summary.Cell(row, 2).Value = m.In;
            summary.Cell(row, 3).Value = m.Out;
            summary.Cell(row, 4).Value = m.Net;
            row++;
        }
        summary.Cell(row, 1).Value = "Toplam";
        summary.Cell(row, 2).Value = report.TotalIn;
        summary.Cell(row, 3).Value = report.TotalOut;
        summary.Cell(row, 4).Value = report.Net;
        summary.Row(row).Style.Font.Bold = true;
        row += 2;
        summary.Cell(row, 1).Value = "Gider";
        summary.Cell(row, 4).Value = -report.Expenses;
        row++;
        summary.Cell(row, 1).Value = "Tahsilat − gider";
        summary.Cell(row, 4).Value = report.NetAfterExpenses;
        summary.Row(row).Style.Font.Bold = true;
        summary.Range(4, 2, row, 4).Style.NumberFormat.Format = money;
        summary.Columns().AdjustToContents();

        var lines = workbook.Worksheets.Add("Hareketler");
        Header(lines, 1, "Gün", "Girildi", "Rezervasyon", "Misafir", "Oda", "Tür", "Yöntem", "Tutar", "Kaydeden", "Not");
        row = 2;
        foreach (var e in report.Entries.AsEnumerable().Reverse())
        {
            lines.Cell(row, 1).Value = e.Date;
            lines.Cell(row, 2).Value = e.EnteredAt;
            lines.Cell(row, 3).Value = e.ReservationId;
            lines.Cell(row, 4).Value = e.GuestName;
            lines.Cell(row, 5).Value = e.RoomCode;
            lines.Cell(row, 6).Value = e.KindName;
            lines.Cell(row, 7).Value = e.MethodName;
            lines.Cell(row, 8).Value = e.Amount;
            lines.Cell(row, 9).Value = e.CreatedBy ?? "";
            lines.Cell(row, 10).Value = e.Note ?? "";
            row++;
        }
        lines.Column(1).Style.DateFormat.Format = "dd.MM.yyyy";
        lines.Column(2).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
        lines.Column(8).Style.NumberFormat.Format = money;
        lines.Columns().AdjustToContents();

        var costs = workbook.Worksheets.Add("Giderler");
        Header(costs, 1, "Gün", "Açıklama", "Kategori", "Tutar", "Ekleyen");
        row = 2;
        foreach (var e in expenses)
        {
            costs.Cell(row, 1).Value = e.Date;
            costs.Cell(row, 2).Value = e.Description;
            costs.Cell(row, 3).Value = e.Category;
            costs.Cell(row, 4).Value = e.Amount;
            costs.Cell(row, 5).Value = e.CreatedBy ?? "";
            row++;
        }
        costs.Column(1).Style.DateFormat.Format = "dd.MM.yyyy";
        costs.Column(4).Style.NumberFormat.Format = money;
        costs.Columns().AdjustToContents();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Header(IXLWorksheet sheet, int row, params string[] titles)
    {
        for (var i = 0; i < titles.Length; i++)
        {
            var cell = sheet.Cell(row, i + 1);
            cell.Value = titles[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1B2A4A");
            cell.Style.Font.FontColor = XLColor.White;
        }
    }
}
