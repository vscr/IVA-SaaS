using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 26.11.2026 — Doluluk Takvimi gün bilgi penceresi Bugün önizlemesinin görünümüne geçti; Toplu satışa aç / kapat metinleri.
// Kaynak denetimleri her ortamda çalışır. HTTP (SQL): TenantHttpIsolationAcceptanceTests.CalendarReservationSheet…;
// rezervasyonsuz gün ve düzen davranışı Node ile: node --test IVA.HotelManagement.Tests/js/admin-calendar-sheet.test.js
public sealed class CalendarDaySheetTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));
    private static string CalendarView => Read("Views", "Admin", "Calendar", "Index.cshtml");
    private static string CalendarScript => Read("wwwroot", "js", "pages", "admin-calendar.js");
    private static string SheetCss => Read("wwwroot", "css", "pages", "admin-reservation-sheet.css");

    [Theory]
    [InlineData("Esnek", BoardType.BedAndBreakfast, true, ReservationPriceOrigin.Own, "Oda + Kahvaltı · Esnek")]
    [InlineData(null, BoardType.RoomOnly, false, ReservationPriceOrigin.Own, "Sadece Oda · Standart")]
    [InlineData(null, null, true, ReservationPriceOrigin.Own, "Kahvaltı dahil (eski kayıt) · Standart")]   // eski kayıt
    [InlineData(null, null, false, ReservationPriceOrigin.Own, "Standart")]
    [InlineData(null, null, false, ReservationPriceOrigin.Channel, "Kanal fiyatı")]
    [InlineData(null, null, true, ReservationPriceOrigin.Agency, "Oda + Kahvaltı · Acente fiyatı")]
    [InlineData("Oda + Kahvaltı", BoardType.BedAndBreakfast, true, ReservationPriceOrigin.Own, "Oda + Kahvaltı")]
    public void PackageLineUsesTheExistingBoardAndPlanHelpers(string? plan, BoardType? board, bool breakfast, ReservationPriceOrigin origin, string expected) =>
        Assert.Equal(expected, ReservationPlanText.Package(plan, board, breakfast, origin));

    [Fact]
    public void CalendarSheetUsesTheTodayPreviewWindowAndSharedStyles()
    {
        var view = CalendarView;
        var modal = Regex.Match(view, "<div class=\"modal fade dash-sheet\" id=\"dayDetailModal\"[\\s\\S]*?\r?\n</div>").Value;
        Assert.NotEmpty(modal);
        Assert.Contains("aria-labelledby=\"resPreviewTitle\"", modal);
        Assert.Contains("class=\"dash-sheet-close\" data-bs-dismiss=\"modal\" aria-label=\"Kapat\"", modal);
        Assert.Contains("class=\"dash-sheet-body\" id=\"dayDetailBody\"", modal);
        Assert.DoesNotContain("style=", modal);
        Assert.DoesNotContain("dayDetailTitle", view);
        Assert.Contains("<link rel=\"stylesheet\" href=\"~/css/pages/admin-reservation-sheet.css\" asp-append-version=\"true\" />", view);
        var sheet = view.IndexOf("src=\"~/js/pages/admin-calendar-sheet.js\" asp-append-version=\"true\"", StringComparison.Ordinal);
        var page = view.IndexOf("src=\"~/js/pages/admin-calendar.js\" asp-append-version=\"true\"", StringComparison.Ordinal);
        Assert.True(sheet > 0 && page > sheet, "admin-calendar-sheet.js admin-calendar.js'ten önce yüklenmeli.");

        // Bugün sayfası aynı dosyayı yükler; kurallar admin-dashboard.css'ten taşındı (kopya yok).
        Assert.Contains("href=\"~/css/pages/admin-reservation-sheet.css\"", Read("Views", "Admin", "Dashboard", "Index.cshtml"));
        var dashboardCss = Read("wwwroot", "css", "pages", "admin-dashboard.css");
        foreach (var rule in new[] { ".dash-sheet .modal-dialog {", ".rp-guest {", ".rp-stay {", ".rp-facts {", ".rp-actions {", ".rp-skel {" })
        {
            Assert.DoesNotContain(rule, dashboardCss);
            Assert.Contains(rule, SheetCss);
        }
        // Takvime eklenen kurallar yalnız panel değişkenleriyle renklenir.
        var calendarPart = SheetCss[SheetCss.IndexOf("/* ----- Doluluk Takvimi gün bilgi penceresi", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", calendarPart);
    }

    [Fact]
    public void ReservationDaysLoadTheServerSheet_OtherDaysUseTheSheetHelper()
    {
        var script = CalendarScript;
        var show = Regex.Match(script, @"function showDayDetail\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.NotEmpty(show);
        Assert.Contains("loadReservationSheet(d, seq)", show);
        Assert.Contains("sheetCalc.renderDay(d,", show);
        Assert.DoesNotContain("<p", show);                       // rezervasyon HTML'i JS'te yazılmaz
        Assert.Contains("fetch('/Admin/Calendar/ReservationSheet?id=' + encodeURIComponent(Number(d.reservationId))", script);
        Assert.Contains("'Rezervasyon bulunamadı; silinmiş olabilir.'", script);
        // Düğmeler satır içi betik taşımaz; işlem pencerenin açıldığı hücreden okunur.
        Assert.Contains("event.target.closest('[data-sheet-action]')", script);
        foreach (var gone in new[] { "statusMap", "quickEditButton", "jsArg(", "getReservationStatusText" })
            Assert.DoesNotContain(gone, script);
        var sheetJs = Read("wwwroot", "js", "pages", "admin-calendar-sheet.js");
        Assert.DoesNotContain("onclick", sheetJs);
        Assert.DoesNotContain("style=", sheetJs);
    }

    [Fact]
    public void SheetPartialsHaveCalendarModeWithoutApprovalOrInlineScript()
    {
        var single = Read("Views", "Admin", "Dashboard", "_ReservationPreview.cshtml");
        Assert.Contains("var canApprove = !calendar && ViewBag.CanApprove == true", single);
        Assert.Contains("@ReservationPlanText.Package(Model.RatePlanName, Model.BoardType, Model.BreakfastIncluded, Model.PriceOrigin)", single);
        Assert.Contains("@(calendar ? \"Toplam\" : \"Tutar\")", single);
        Assert.Matches(new Regex(@"@if \(showFinance\)\s*\{\s*<div><dt>@\(calendar"), single);
        var group = Read("Views", "Admin", "Dashboard", "_GroupReservationPreview.cshtml");
        Assert.Contains("else if (ViewBag.CanApprove == true && pending > 0)", group);
        var actions = Read("Views", "Admin", "Calendar", "_ReservationSheetActions.cshtml");
        Assert.Contains("Rezervasyonu Gör", actions);
        Assert.Matches(new Regex(@"@if \(ViewBag\.CanQuickEdit == true\)\s*\{\s*<button type=""button"" class=""btn rp-btn rp-btn-primary"" data-sheet-action=""quick-edit"""), actions);
        Assert.DoesNotContain("onclick", actions);

        var controller = Read("Controllers", "Admin", "CalendarController.cs");
        Assert.Matches(new Regex(@"\[HttpGet\]\s*\[StaffAllowed\]\s*\[RequirePermission\(""reservations\.view""\)\]\s*public async Task<IActionResult> ReservationSheet\(int id\)"), controller);
        Assert.Contains("ViewBag.CanQuickEdit = !StaffAccess.IsStaffOnly(User);", controller);
        Assert.Contains("ViewBag.ShowFinance = await CanAsync(\"dashboard.finance\");", controller);
    }

    [Fact]
    public void BulkWindowSaysOpenAndCloseForSale()
    {
        var view = CalendarView;
        Assert.DoesNotContain("Toplu Kapat / Aç", view);
        Assert.Contains("<i class=\"bi bi-calendar-range me-1\" aria-hidden=\"true\"></i> Toplu satışa aç / kapat", view);   // sayfa düğmesi
        var start = view.IndexOf("<div class=\"modal fade\" id=\"bulkBlockModal\"", StringComparison.Ordinal);
        var end = view.IndexOf("@Html.AntiForgeryToken()", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var modal = view[start..end];
        Assert.Contains("<i class=\"bi bi-calendar-range me-1\"></i> Toplu satışa aç / kapat", modal);
        Assert.Contains("\"Satışa aç\" yalnız elle yapılan kapatmaları kaldırır (Booking/Airbnb'ye dokunmaz).", modal);
        Assert.Contains("data-bs-dismiss=\"modal\">Vazgeç</button>", modal);
        Assert.Matches(new Regex(@"id=""bulk_unblockBtn"" onclick=""submitBulkRange\('unblock'\)"">\s*<i class=""bi bi-unlock me-1""></i> Satışa aç\s*</button>"), modal);
        Assert.Matches(new Regex(@"id=""bulk_blockBtn"" onclick=""submitBulkRange\('block'\)"">\s*<i class=""bi bi-lock me-1""></i> Satışa kapat\s*</button>"), modal);
        Assert.DoesNotContain(">Kapat</button>", modal);
        // Sıra ve renk aynı: önce Satışa aç (yeşil çerçeve), sonra Satışa kapat (ana renk).
        Assert.True(modal.IndexOf("btn-outline-success\" id=\"bulk_unblockBtn\"", StringComparison.Ordinal)
                    < modal.IndexOf("btn-admin-primary\" id=\"bulk_blockBtn\"", StringComparison.Ordinal));
    }
}
