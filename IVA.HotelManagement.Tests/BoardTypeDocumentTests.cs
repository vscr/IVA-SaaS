using ClosedXML.Excel;
using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Pansiyon satırı belgelerde (docs/RATE_PLAN_BOARD_TYPES.md §7, karar 8/11): e-posta ve PDF'te "Fiyat seçeneği" (yalnız
// varsayılan dilde; ad Türkçe dondurulur) ve "Pansiyon" (dondurulan koddan belge dilinde). Excel'de "Kahvaltı" sütunu
// "Pansiyon" oldu; tipi boş eski kayıtta kahvaltı işareti okunur.
public sealed class BoardTypeDocumentTests
{
    private const string PlanName = "Yarım Pansiyon Esnek";

    private sealed class DocumentTenant : ITenantContext
    {
        public Guid Id { get; } = Guid.NewGuid();
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "board", "Board Hotel", "Europe/Istanbul");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => null;
    }

    private static readonly Dictionary<string, Dictionary<string, string>> Translations = new()
    {
        ["tr"] = new(),
        ["en"] = new()
        {
            ["board.label"] = "Meal plan", ["board.half_board"] = "Half board", ["board.half_board_desc"] = "Breakfast and dinner",
            ["board.legacy_breakfast"] = "Breakfast included", ["rateplan.label"] = "Rate option"
        },
        ["ar"] = new()
        {
            ["board.label"] = "نظام الوجبات", ["board.half_board"] = "نصف إقامة", ["board.half_board_desc"] = "الإفطار والعشاء",
            ["board.legacy_breakfast"] = "يشمل الإفطار", ["rateplan.label"] = "خيار السعر"
        }
    };

    private static async Task<ApplicationDbContext> DatabaseAsync(ITenantContext tenant, string? name = null)
    {
        var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(name ?? "iva-board-" + Guid.NewGuid().ToString("N")).Options, tenant);
        if (await context.Reservations.AnyAsync()) return context;
        var room = new Room { Name = "Çınar Süit", RoomCode = "B-1", Capacity = 4 };
        context.Reservations.AddRange(
            new Reservation
            {
                Room = room, GuestName = "Öykü Misafir", GuestEmail = "guest@example.test", Status = ReservationStatus.Confirmed,
                CheckInDate = new DateTime(2026, 12, 1), CheckOutDate = new DateTime(2026, 12, 4), GuestCount = 2,
                TotalPrice = 3900, Source = ReservationSources.Direct, RatePlanName = PlanName, BoardType = BoardType.HalfBoard
            },
            new Reservation
            {
                Room = room, GuestName = "Eski Kayıt", Status = ReservationStatus.Confirmed,
                CheckInDate = new DateTime(2026, 12, 10), CheckOutDate = new DateTime(2026, 12, 12), GuestCount = 2,
                TotalPrice = 2000, Source = ReservationSources.Direct, BreakfastIncluded = true
            });
        await context.SaveChangesAsync();
        return context;
    }

    [Theory]
    [InlineData("tr", "Pansiyon", "Yarım Pansiyon — Kahvaltı ve akşam yemeği", true)]
    [InlineData("en", "Meal plan", "Half board — Breakfast and dinner", false)]
    [InlineData("ar", null, null, false)]
    public async Task Pdf_prints_board_in_document_language_and_plan_name_only_in_default_language(
        string lang, string? label, string? board, bool planName)
    {
        await using var context = await DatabaseAsync(new DocumentTenant());
        var reservation = await context.Reservations.SingleAsync(r => r.GuestEmail != null);
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var settings = new Dictionary<string, string?> { ["site_name"] = "Board Hotel" };
        var service = new ReservationPdfService(context,
            NotificationDeliveryTests.Stub.For<ITranslationService>(_ => Task.FromResult(Translations[lang])),
            NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(settings)),
            new FixedSiteAddress("https://board.example.com"));
        var bytes = await service.GenerateConfirmationPdfAsync(reservation.Id, lang);
        Assert.NotNull(bytes);
        using var pdf = PdfDocument.Open(bytes);
        var text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
        Assert.DoesNotContain('�', text);
        if (label != null) Assert.Contains(label, text);
        if (board != null) Assert.Contains(board, text);
        Assert.Equal(planName, text.Contains(PlanName));
        if (lang != "tr") Assert.DoesNotContain("Kahvaltı ve akşam yemeği", text);   // Türkçe metin yabancı belgede yok
        if (lang == "ar") Assert.Contains(text, c => c is >= '؀' and <= 'ۿ' || c is >= 'ﹰ' and <= '﻿');
        await SaveEvidenceAsync($"board-confirmation-{lang}.pdf", bytes!);
    }

    [Fact]
    public async Task Excel_board_column_shows_frozen_board_and_legacy_breakfast()
    {
        await using var context = await DatabaseAsync(new DocumentTenant());
        var bytes = await new ReservationExcelExportService(new ReservationRepository(context)).ExportToExcelAsync(new ReservationFilterDto());
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheet("Rezervasyonlar");
        Assert.Equal("Pansiyon", sheet.Cell(1, 13).GetString());
        var values = Enumerable.Range(2, 2).Select(r => sheet.Cell(r, 13).GetString()).OrderBy(v => v).ToArray();
        Assert.Equal(new[] { "Kahvaltı dahil (eski kayıt)", "Yarım Pansiyon — Kahvaltı ve akşam yemeği" }, values);
    }

    [Theory]
    [InlineData("tr", "Pansiyon", "Yarım Pansiyon — Kahvaltı ve akşam yemeği", true)]
    [InlineData("en", "Meal plan", "Half board — Breakfast and dinner", false)]
    [InlineData("ar", "نظام الوجبات", "نصف إقامة — الإفطار والعشاء", false)]
    public async Task Guest_email_prints_board_row_in_guest_language(string lang, string label, string board, bool planName)
    {
        var tenant = new DocumentTenant();
        var dbName = "iva-board-mail-" + Guid.NewGuid().ToString("N");
        await using (var seed = await DatabaseAsync(tenant, dbName)) { }
        var mail = new CapturingMail();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ITenantContext>(tenant);
        services.AddScoped(_ => new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(dbName).Options, tenant));
        services.AddSingleton<IEmailService>(mail);
        services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings())));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ISiteSettingService>(_ => Task.FromResult(new Dictionary<string, string?>())));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ITranslationService>(m => Task.FromResult(Translations[lang])));
        services.AddSingleton(NotificationDeliveryTests.Stub.For<ILanguageService>(m => Task.FromResult<LanguageDto?>(m.Name switch
        {
            "GetLanguageByCodeAsync" => new LanguageDto { Code = lang, IsActive = true, IsRtl = lang == "ar" },
            "GetDefaultLanguageAsync" => new LanguageDto { Code = "tr", IsActive = true, IsDefault = true },
            _ => null
        })));
        services.AddScoped<NotificationDeliveryContext>();
        services.AddScoped<IReservationNotificationService, ReservationNotificationService>();
        await using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var id = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Reservations
            .Where(r => r.GuestEmail != null).Select(r => r.Id).SingleAsync();

        await scope.ServiceProvider.GetRequiredService<IReservationNotificationService>().NotifyNewReservationAsync(id, lang);

        await SaveEvidenceAsync($"board-email-{lang}.html", System.Text.Encoding.UTF8.GetBytes(mail.Bodies.Single()));
        var html = System.Net.WebUtility.HtmlDecode(Assert.Single(mail.Bodies));
        Assert.Contains(label, html);
        Assert.Contains(board, html);
        Assert.Equal(planName, html.Contains(PlanName));
    }

    // Görsel kanıt: IVA_PORTABLE_DOCUMENT_EVIDENCE tanımlıysa belge oraya yazılır (PortableDocumentTests ile aynı).
    private static async Task SaveEvidenceAsync(string name, byte[] bytes)
    {
        var root = Environment.GetEnvironmentVariable("IVA_PORTABLE_DOCUMENT_EVIDENCE");
        if (string.IsNullOrEmpty(root)) return;
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, name), bytes);
    }

    private sealed class CapturingMail : IEmailService
    {
        public List<string> Bodies { get; } = [];
        public Task<bool> IsEnabledAsync() => Task.FromResult(true);
        public Task<(bool Success, string? Error)> SendEmailAsync(string toEmail, string toName, string subject, string htmlBody)
        {
            Bodies.Add(htmlBody);
            return Task.FromResult((true, (string?)null));
        }
    }
}
