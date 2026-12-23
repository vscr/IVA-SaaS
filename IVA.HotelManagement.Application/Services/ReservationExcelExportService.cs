using ClosedXML.Excel;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Application.Services;

public class ReservationExcelExportService : IReservationExcelExportService
{
    private readonly IReservationRepository _reservationRepository;
    private readonly ILookupService? _lookups;
    private readonly TimeZoneInfo _hotelZone;

    public ReservationExcelExportService(IReservationRepository reservationRepository, ILookupService? lookups = null, ITenantContext? tenant = null)
    {
        _reservationRepository = reservationRepository;
        _hotelZone = TenantTimeZone.Resolve(tenant?.IsResolved == true ? tenant.Tenant.TimeZoneId : null);
        _lookups = lookups;
    }

    public async Task<byte[]> ExportToExcelAsync(ReservationFilterDto filter)
    {
        // Kaynak ve ödeme yöntemi adları Tanım Listeleri'nden (Heritage); servis yoksa varsayılan adlar.
        var sourceNames = _lookups == null ? LookupNames.Defaults(LookupKind.ReservationSource) : await _lookups.GetNamesAsync(LookupKind.ReservationSource);
        var paymentNames = _lookups == null ? LookupNames.Defaults(LookupKind.PaymentMethod) : await _lookups.GetNamesAsync(LookupKind.PaymentMethod);
        // Export, sayfalamayı yok sayıp filtreye uyan TÜM kayıtları çekiyor —
        // Admin/ReservationManagement sayfasındaki filtreleri aynen kullanıyor
        // (Arama, Oda, Durum, Kaynak, Ödeme Durumu, Gecikmiş Çıkış, tarih aralığı).
        var exportFilter = new ReservationFilterDto
        {
            SearchTerm = filter.SearchTerm,
            RoomId = filter.RoomId,
            Status = filter.Status,
            Source = filter.Source,
            PaymentStatus = filter.PaymentStatus,
            OverdueCheckout = filter.OverdueCheckout,
            ExcludeCancelled = filter.ExcludeCancelled,
            CheckoutToday = filter.CheckoutToday,
            CurrentlyStaying = filter.CurrentlyStaying,
            DateFrom = filter.DateFrom,
            DateTo = filter.DateTo,
            Page = 1,
            PageSize = int.MaxValue,
            SortBy = filter.SortBy ?? "CheckInDate",
            SortDir = filter.SortDir ?? "desc"
        };

        var (items, _) = await _reservationRepository.GetFilteredAsync(exportFilter);

        using var workbook = BundledDocumentFonts.CreateWorkbook();
        var sheet = workbook.Worksheets.Add("Rezervasyonlar");

        var headers = new[]
        {
            "ID", "Misafir Adı", "Telefon", "E-posta", "Oda", "Kaynak", "Durum",
            "Giriş", "Çıkış", "Gece", "Yetişkin", "Çocuk", "Pansiyon", "Ödeme Yöntemi",
            "Tutar", "Ödenen", "Kalan", "Rez. Tarihi", "Not"
        };

        for (int i = 0; i < headers.Length; i++)
        {
            var cell = sheet.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1B2A4A");
            cell.Style.Font.FontColor = XLColor.White;
        }

        int row = 2;
        foreach (var r in items)
        {
            sheet.Cell(row, 1).Value = r.Id;
            sheet.Cell(row, 2).Value = r.GuestName;
            sheet.Cell(row, 3).Value = r.GuestPhone ?? "";
            sheet.Cell(row, 4).Value = r.GuestEmail ?? "";
            sheet.Cell(row, 5).Value = r.Room?.RoomCode ?? "";
            sheet.Cell(row, 6).Value = sourceNames[r.Source];
            sheet.Cell(row, 7).Value = GetStatusText(r.Status);
            sheet.Cell(row, 8).Value = r.CheckInDate;
            sheet.Cell(row, 8).Style.DateFormat.Format = "dd.MM.yyyy";
            sheet.Cell(row, 9).Value = r.CheckOutDate;
            sheet.Cell(row, 9).Style.DateFormat.Format = "dd.MM.yyyy";
            sheet.Cell(row, 10).Value = (r.CheckOutDate - r.CheckInDate).Days;
            sheet.Cell(row, 11).Value = r.GuestCount;
            sheet.Cell(row, 12).Value = r.ChildCount;
            sheet.Cell(row, 13).Value = BoardTypes.DescribeTurkish(r.BoardType, r.BreakfastIncluded) ?? "";
            sheet.Cell(row, 14).Value = paymentNames[r.PaymentMethod];
            sheet.Cell(row, 15).Value = r.TotalPrice;
            sheet.Cell(row, 16).Value = r.PaidAmount;
            sheet.Cell(row, 17).Value = r.TotalPrice - r.PaidAmount;
            sheet.Cell(row, 18).Value = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc), _hotelZone);
            sheet.Cell(row, 18).Style.DateFormat.Format = "dd.MM.yyyy HH:mm";
            sheet.Cell(row, 19).Value = r.Notes ?? "";
            row++;
        }

        // Para birimi kolonlarına ₺ formatı
        if (row > 2)
        {
            var priceRange = sheet.Range(2, 15, row - 1, 17);
            priceRange.Style.NumberFormat.Format = "#,##0 ₺";
        }

        sheet.Columns().AdjustToContents();
        sheet.SheetView.FreezeRows(1);
        sheet.RangeUsed()?.SetAutoFilter();

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }


    private static string GetStatusText(ReservationStatus s) => s switch
    {
        ReservationStatus.Pending => "Onay Bekliyor",
        ReservationStatus.Confirmed => "Onaylı",
        ReservationStatus.CheckedIn => "Giriş Yapıldı",
        ReservationStatus.CheckedOut => "Çıkış Yapıldı",
        ReservationStatus.Cancelled => "İptal Edildi",
        ReservationStatus.NoShow => "Gelmedi",
        _ => s.ToString()
    };

}
