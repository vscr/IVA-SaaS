using System.Globalization;
using ClosedXML.Excel;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task DownloadFilenamesTurkishCharactersAndCalendarDatesRemainExactAndTenantBound()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "utf-download-a"); var b = await HotelAsync(host, "utf-download-b");
        var fa = await DownloadFixtureAsync(host, a, "İğdır Şule Çınar", 1);
        var fb = await DownloadFixtureAsync(host, b, "Özgür Güneş Çağrı", 10);
        await DownloadPdfModuleAsync(host, a, true); await DownloadPdfModuleAsync(host, b, true);
        var before = await DownloadDigestAsync(host);
        foreach (var (hotel, own, foreign) in new[] { (a, fa, fb), (b, fb, fa) })
        {
            using var client = host.Client(hotel.Host); await IsolatedSaasHost.LoginAsync(client, hotel.Email);
            using (var response = await client.GetAsync("/Admin/ReservationManagement/Export"))
            {
                AssertDownloadHeaders(response, XlsxType, ".xlsx");
                var filename = (response.Content.Headers.ContentDisposition!.FileNameStar ?? response.Content.Headers.ContentDisposition.FileName)!.Trim('"');
                Assert.Matches("^rezervasyonlar_[0-9]{8}_[0-9]{4}\\.xlsx$", filename);
                Assert.True(DateTime.TryParseExact(filename["rezervasyonlar_".Length..^5], "yyyyMMdd_HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
                using var workbook = new XLWorkbook(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
                AssertReservationRows(workbook, own, [own.Confirmed, own.Pending, own.Cancelled]);
                Assert.Contains(own.Marker, WorkbookText(workbook)); Assert.DoesNotContain(foreign.Marker, WorkbookText(workbook));
                var dateCell = workbook.Worksheet(1).RowsUsed().Skip(1).Single(row => row.Cell(1).GetValue<int>() == own.Confirmed.Id).Cell(8);
                Assert.Equal(XLDataType.DateTime, dateCell.DataType); Assert.Equal(own.Confirmed.CheckInDate, dateCell.GetDateTime());
            }
            using (var response = await client.GetAsync($"/Reservation/ConfirmationPdf/{own.Confirmed.Id}"))
            {
                AssertDownloadHeaders(response, "application/pdf", ".pdf");
                Assert.Equal($"Rezervasyon-{own.Confirmed.Id:D5}.pdf", (response.Content.Headers.ContentDisposition!.FileNameStar ?? response.Content.Headers.ContentDisposition.FileName)!.Trim('"'));
                using var pdf = PdfDocument.Open(await response.Content.ReadAsByteArrayAsync());
                var text = string.Join("\n", pdf.GetPages().Select(page => ContentOrderTextExtractor.GetText(page)));
                Assert.Contains(own.Marker, text); Assert.DoesNotContain(foreign.Marker, text);
                Assert.Contains(own.Confirmed.CheckInDate.ToString("dd MMMM yyyy, dddd", CultureInfo.GetCultureInfo("tr-TR")), text);
                Assert.Contains(own.Confirmed.CheckOutDate.ToString("dd MMMM yyyy, dddd", CultureInfo.GetCultureInfo("tr-TR")), text);
            }
        }
        Assert.Equal(before, await DownloadDigestAsync(host));
        await EvidenceAsync("turkish-downloads-d94", new { tenants = 2, exactFilenamePatterns = true,
            turkishLettersParsed = true, excelTypedDateAndPdfTurkishCalendarDate = true, realBrowserDownloadAccepted = false });
    }
}
