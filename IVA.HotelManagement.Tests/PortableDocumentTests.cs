using ClosedXML.Excel;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PortableDocumentTests
{
    private sealed class DocumentTenant : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant { get; } = new(Guid.NewGuid(), "portable", "Synthetic Hotel", "Europe/Istanbul");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => null;
    }

    private static async Task<ApplicationDbContext> DatabaseAsync()
    {
        var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("iva-portable-" + Guid.NewGuid().ToString("N")).Options, new DocumentTenant());
        var room = new Room { Name = "Çınar Süit – غرفة اختبار", RoomCode = "P-12", Capacity = 4 };
        context.Reservations.Add(new Reservation
        {
            Room = room, GuestName = "Öykü ŞİĞÜÇ – سليم أحمد", Status = ReservationStatus.Confirmed,
            CheckInDate = new DateTime(2026, 11, 12), CheckOutDate = new DateTime(2026, 11, 15),
            GuestCount = 2, ChildCount = 1, TotalPrice = 12345.67m, PaidAmount = 2345.67m,
            Source = ReservationSources.Direct
        });
        await context.SaveChangesAsync();
        return context;
    }

    private static ReservationPdfService PdfService(ApplicationDbContext context, string language)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = true;
        var translations = language == "ar" ? new Dictionary<string, string>
        {
            ["pdf.title"] = "تأكيد الحجز", ["reservation.guest_name"] = "اسم الضيف",
            ["email.field.villa"] = "الغرفة", ["reservation.checkin"] = "تاريخ الوصول",
            ["reservation.checkout"] = "تاريخ المغادرة", ["reservation.total_price"] = "المبلغ الإجمالي",
            ["confirmation.confirmed_note"] = "تم تأكيد حجزكم. مرحباً بكم في الفندق.",
            ["pdf.view_all_rooms"] = "شاهد جميع الغرف"
        } : new Dictionary<string, string>();
        var settings = new Dictionary<string, string?>
        {
            ["site_name"] = "Çınar Test Oteli / فندق الاختبار",
            ["contact_address"] = "İstanbul, Türkiye / إسطنبول"
        };
        return new ReservationPdfService(context,
            NotificationDeliveryTests.Stub.For<ITranslationService>(_ => Task.FromResult(translations)),
            NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(settings)),
            new FixedSiteAddress("https://portable.example.com"));
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    [InlineData("ar")]
    public async Task RealConfirmationEmbedsLatinAndArabicWithoutMissingGlyphs(string language)
    {
        await using var context = await DatabaseAsync();
        var reservation = await context.Reservations.SingleAsync();
        var bytes = await PdfService(context, language).GenerateConfirmationPdfAsync(reservation.Id, language);
        Assert.NotNull(bytes);
        using var pdf = PdfDocument.Open(bytes);
        Assert.Equal(1, pdf.NumberOfPages);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.Contains("Öykü ŞİĞÜÇ", text);
        Assert.Contains("Çınar", text);
        Assert.Contains("2026", text);
        Assert.Contains(text, character => character is >= '\u0600' and <= '\u06ff');
        Assert.DoesNotContain('\ufffd', text);
        var fontNames = pdf.GetPage(1).Letters.Select(letter => letter.FontName ?? "").Distinct().ToArray();
        Assert.Contains(fontNames, name => name.Contains("NotoSans", StringComparison.Ordinal));
        Assert.Contains(fontNames, name => name.Contains("NotoSansArabic", StringComparison.Ordinal));
        Assert.DoesNotContain(fontNames, name => name.Contains("Arial") || name.Contains("Tahoma"));
        await SaveEvidenceAsync("confirmation-" + language + ".pdf", bytes);
    }

    [Theory]
    [InlineData("tr")]
    [InlineData("en")]
    [InlineData("ar")]
    public async Task ConfirmationPdfKeepsTotalAndPaidCents(string language)
    {
        await using var context = await DatabaseAsync();
        var row = await context.Reservations.SingleAsync();
        row.TotalPrice = 1399.50m; row.PaidAmount = 700.25m;
        await context.SaveChangesAsync();
        var bytes = await PdfService(context, language).GenerateConfirmationPdfAsync(row.Id, language);
        Assert.NotNull(bytes);
        using var pdf = PdfDocument.Open(bytes);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.Contains("1.399,50", text);
        Assert.Contains("700,25", text);
        Assert.DoesNotContain("1.400", text);
        await SaveEvidenceAsync("r2-cents-" + language + ".pdf", bytes!);
    }

    [Fact]
    public async Task ReservationExcelRoundTripsTurkishArabicDatesAmountsAndMeasuredColumns()
    {
        await using var context = await DatabaseAsync();
        var bytes = await new ReservationExcelExportService(new ReservationRepository(context))
            .ExportToExcelAsync(new ReservationFilterDto());
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheet("Rezervasyonlar");
        Assert.Equal(2, sheet.RowsUsed().Count());
        Assert.Equal("Öykü ŞİĞÜÇ – سليم أحمد", sheet.Cell(2, 2).GetString());
        Assert.Equal(new DateTime(2026, 11, 12), sheet.Cell(2, 8).GetDateTime());
        Assert.Equal(12345.67m, sheet.Cell(2, 15).GetValue<decimal>());
        Assert.Equal(2345.67m, sheet.Cell(2, 16).GetValue<decimal>());
        Assert.Equal(10000m, sheet.Cell(2, 17).GetValue<decimal>());
        Assert.Equal(BundledDocumentFonts.LatinFamily, sheet.Cell(2, 2).Style.Font.FontName);
        Assert.All(sheet.ColumnsUsed(), column => Assert.InRange(column.Width, 1, 255));
        Assert.True(sheet.Column(2).Width > sheet.Column(1).Width);
        await SaveEvidenceAsync("reservations.xlsx", bytes);
    }

    [Fact]
    public async Task ConcurrentPdfAndExcelUseCompleteFontRegistration()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(index => Task.Run(async () =>
        {
            await using var context = await DatabaseAsync();
            var reservation = await context.Reservations.SingleAsync();
            Assert.NotEmpty((await PdfService(context, "ar").GenerateConfirmationPdfAsync(reservation.Id, "ar"))!);
            using var workbook = BundledDocumentFonts.CreateWorkbook();
            var sheet = workbook.AddWorksheet("Ölçüm");
            sheet.Cell(1, 1).Value = "İıŞşĞğÇçÖöÜü العربية " + index;
            sheet.Columns().AdjustToContents();
            Assert.InRange(sheet.Column(1).Width, 10, 100);
        })));
    }

    private static async Task SaveEvidenceAsync(string name, byte[] bytes)
    {
        var root = Environment.GetEnvironmentVariable("IVA_PORTABLE_DOCUMENT_EVIDENCE");
        if (string.IsNullOrEmpty(root)) return;
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Evidence path must be absolute.");
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, name), bytes);
    }
}
