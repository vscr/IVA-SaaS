using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private sealed record DownloadFixture(Reservation Confirmed, Reservation Pending, Reservation Cancelled, string Marker, decimal Scale);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ReservationWorkbookDownloadsApplyFiltersTenantScopeAndCurrentRoles()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "download-res-a");
        var b = await HotelAsync(host, "download-res-b");
        var fa = await DownloadFixtureAsync(host, a, "DOWNLOAD_A", 1);
        var fb = await DownloadFixtureAsync(host, b, "DOWNLOAD_B", 10);
        var before = await DownloadDigestAsync(host);
        var cookies = new CookieContainer();
        using var ca = host.Client(a.Host, cookies);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, b.Email);
        const string path = "/Admin/ReservationManagement/Export";
        foreach (var (client, own, foreign) in new[] { (ca, fa, fb), (cb, fb, fa) })
        {
            using var all = await DownloadWorkbookAsync(client, path + "?Page=99&PageSize=1&SortBy=GuestName&SortDir=asc");
            AssertReservationRows(all, own, [own.Confirmed, own.Pending, own.Cancelled]);
            Assert.DoesNotContain(foreign.Marker, WorkbookText(all));
            using var filtered = await DownloadWorkbookAsync(client, path + $"?Status=Confirmed&DateFrom={Day:yyyy-MM-dd}&DateTo={Day.AddDays(2):yyyy-MM-dd}&Page=99&PageSize=1");
            AssertReservationRows(filtered, own, [own.Confirmed]);
            using var searched = await DownloadWorkbookAsync(client, path + "?SearchTerm=" + Uri.EscapeDataString(own.Marker + "_SECOND"));
            AssertReservationRows(searched, own, [own.Pending]);
            using var foreignSearch = await DownloadWorkbookAsync(client, path + "?SearchTerm=" + foreign.Marker);
            AssertReservationRows(foreignSearch, own, []);
        }
        using (var foreignRoom = await DownloadWorkbookAsync(ca, path + "?RoomId=" + b.Room)) AssertReservationRows(foreignRoom, fa, []);
        using var anonymous = host.Client(a.Host);
        using var replayB = host.Client(b.Host);
        using (var denied = await anonymous.GetAsync(path)) AssertLoginChallenge(denied);
        using (var copied = new HttpRequestMessage(HttpMethod.Get, path))
        {
            copied.Headers.Add("Cookie", cookies.GetCookieHeader(ca.BaseAddress!));
            using var denied = await replayB.SendAsync(copied);
            AssertLoginChallenge(denied);
        }
        foreach (var role in new[] { TenantRole.Staff, TenantRole.Agency })
        {
            await MembershipAndLoginAsync(host, a, ca, role);
            using var denied = await ca.GetAsync(path);
            AssertAccessDenied(denied);
        }
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Administrator);
        using (var allowed = await DownloadWorkbookAsync(ca, path)) AssertReservationRows(allowed, fa, [fa.Confirmed, fa.Pending, fa.Cancelled]);
        await MembershipAsync(host, a, TenantRole.Administrator, false);
        using (var denied = await ca.GetAsync(path)) AssertLoginChallenge(denied);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(path)).StatusCode);
        Assert.Equal(before, await DownloadDigestAsync(host));
        await EvidenceAsync("downloads-reservations", new { tenants = 2, realXlsxParsed = true,
            ownRowsAndTotalsReconciled = true, filterAndUnpagedExportVerified = true, foreignRoomAndSearchEmpty = true,
            anonymousStaffAgencyRevokedAndCopiedCookieDenied = true, administratorAllowed = true,
            noStoreAndAttachmentVerified = true, sourceBusinessDataUnchanged = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CashAndTranslationWorkbooksReconcileWithinTenantAndEnforceRoles()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "download-cash-a");
        var b = await HotelAsync(host, "download-cash-b");
        var fa = await DownloadFixtureAsync(host, a, "CASH_A", 1);
        var fb = await DownloadFixtureAsync(host, b, "CASH_B", 10);
        var before = await DownloadDigestAsync(host);
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email);
        await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var cashPath = $"/Admin/Cash/Excel?from={Day:yyyy-MM-dd}&to={Day:yyyy-MM-dd}";
        const string translationsPath = "/Admin/Translation/Export?section=download_acceptance";
        foreach (var (client, own, foreign) in new[] { (ca, fa, fb), (cb, fb, fa) })
        {
            using var workbook = await DownloadWorkbookAsync(client, cashPath);
            Assert.Equal(new[] { "Özet", "Hareketler", "Giderler" }, workbook.Worksheets.Select(s => s.Name));
            var lines = workbook.Worksheet("Hareketler");
            Assert.Equal(3, lines.LastRowUsed()!.RowNumber() - 1);
            Assert.All(lines.RowsUsed().Skip(1), r => Assert.Equal(own.Confirmed.Id, r.Cell(3).GetValue<int>()));
            Assert.Equal(300.50m * own.Scale, lines.RowsUsed().Skip(1).Sum(r => r.Cell(8).GetValue<decimal>()));
            Assert.Equal(-100.25m * own.Scale, lines.RowsUsed().Skip(1).Min(r => r.Cell(8).GetValue<decimal>()));
            var summary = workbook.Worksheet("Özet");
            Assert.Equal(300.50m * own.Scale, SummaryAmount(summary, "Toplam"));
            Assert.Equal(-25.25m * own.Scale, SummaryAmount(summary, "Gider"));
            Assert.Equal(275.25m * own.Scale, SummaryAmount(summary, "Tahsilat − gider"));
            Assert.Equal(2, workbook.Worksheet("Giderler").RowsUsed().Count());
            Assert.Equal(25.25m * own.Scale, workbook.Worksheet("Giderler").Cell(2, 4).GetValue<decimal>());
            Assert.DoesNotContain(foreign.Marker, WorkbookText(workbook));
            Assert.DoesNotContain(own.Marker + "_OLD_COST", WorkbookText(workbook));
            using var empty = await DownloadWorkbookAsync(client, $"/Admin/Cash/Excel?from={Day.AddDays(3):yyyy-MM-dd}");
            Assert.Equal(0m, SummaryAmount(empty.Worksheet("Özet"), "Toplam"));
            Assert.Single(empty.Worksheet("Hareketler").RowsUsed());
            using var translations = await DownloadWorkbookAsync(client, translationsPath);
            var sheet = translations.Worksheet("Translations");
            Assert.Equal(2, sheet.RowsUsed().Count());
            Assert.Equal("download.same_key", sheet.Cell(2, 1).GetString());
            Assert.Contains(own.Marker + "_TRANSLATION", WorkbookText(translations));
            Assert.DoesNotContain(foreign.Marker, WorkbookText(translations));
            using var allTranslations = await DownloadWorkbookAsync(client, "/Admin/Translation/Export");
            Assert.Contains(own.Marker + "_TRANSLATION", WorkbookText(allTranslations));
            Assert.DoesNotContain(foreign.Marker, WorkbookText(allTranslations));
        }
        using var anonymous = host.Client(a.Host);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        foreach (var path in new[] { cashPath, translationsPath })
        {
            using (var denied = await anonymous.GetAsync(path)) AssertLoginChallenge(denied);
            Assert.Equal(HttpStatusCode.NotFound, (await platform.GetAsync(path)).StatusCode);
        }
        foreach (var role in new[] { TenantRole.Staff, TenantRole.Agency })
        {
            await MembershipAndLoginAsync(host, a, ca, role);
            foreach (var path in new[] { cashPath, translationsPath })
                using (var denied = await ca.GetAsync(path)) AssertAccessDenied(denied);
        }
        await MembershipAndLoginAsync(host, a, ca, TenantRole.Administrator);
        using (var allowed = await DownloadWorkbookAsync(ca, cashPath)) Assert.Equal(300.50m, SummaryAmount(allowed.Worksheet("Özet"), "Toplam"));
        using (var allowed = await DownloadWorkbookAsync(ca, translationsPath)) Assert.Contains("CASH_A_TRANSLATION", WorkbookText(allowed));
        Assert.Equal(before, await DownloadDigestAsync(host));
        await EvidenceAsync("downloads-cash-translations", new { tenants = 2, realXlsxParsed = true,
            tenantACashNet = 300.50m, tenantAExpenses = 25.25m, tenantANetAfterExpenses = 275.25m,
            tenantBCashNet = 3005m, datesReversalExpensesAndEmptyDayReconciled = true,
            sameTranslationKeyDifferentTenantValues = true, rolesAndPlatformDenied = true,
            noStoreAndAttachmentVerified = true, sourceBusinessDataUnchanged = true });
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ConfirmationPdfDownloadsRequireOwnHostTokenRoleStatusAndModule()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var host = await IsolatedSaasHost.StartAsync();
        var a = await HotelAsync(host, "download-pdf-a");
        var b = await HotelAsync(host, "download-pdf-b");
        var fa = await DownloadFixtureAsync(host, a, "PDF_A", 1);
        var fb = await DownloadFixtureAsync(host, b, "PDF_B", 10);
        await DownloadPdfModuleAsync(host, a, true);
        await DownloadPdfModuleAsync(host, b, true);
        var before = await DownloadDigestAsync(host);
        using var ca = host.Client(a.Host);
        using var cb = host.Client(b.Host);
        static string PathFor(Reservation r, bool token = true, string prefix = "") =>
            $"{prefix}/Reservation/ConfirmationPdf/{r.Id}" + (token ? "?t=" + r.GuestAccessToken : "");
        foreach (var (client, own, foreign) in new[] { (ca, fa, fb), (cb, fb, fa) })
        {
            await AssertPdfAsync(client, PathFor(own.Confirmed), own, foreign);
            await AssertPdfAsync(client, PathFor(own.Confirmed, prefix: "/en"), own, foreign);
            foreach (var path in new[] { PathFor(own.Confirmed, false), PathFor(own.Confirmed, false) + "?t=incorrect",
                PathFor(own.Confirmed, false) + "?t=" + own.Pending.GuestAccessToken,
                PathFor(foreign.Confirmed), PathFor(own.Pending), PathFor(own.Cancelled) })
                using (var denied = await client.GetAsync(path)) Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        using var unknown = host.Client("unknown.localhost");
        Assert.Equal(HttpStatusCode.NotFound, (await unknown.GetAsync(PathFor(fa.Confirmed))).StatusCode);
        var cookies = new CookieContainer();
        using var owner = host.Client(a.Host, cookies);
        await IsolatedSaasHost.LoginAsync(owner, a.Email);
        await AssertPdfAsync(owner, PathFor(fa.Confirmed, false), fa, fb);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(PathFor(fb.Confirmed, false))).StatusCode);
        using (var copied = new HttpRequestMessage(HttpMethod.Get, PathFor(fb.Confirmed, false)))
        {
            copied.Headers.Add("Cookie", cookies.GetCookieHeader(owner.BaseAddress!));
            using var denied = await cb.SendAsync(copied);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        await AssertPdfAsync(owner, PathFor(fa.Confirmed, false), fa, fb); // Existing approved Staff reservation-read policy.
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Agency);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(PathFor(fa.Confirmed, false))).StatusCode);
        await MembershipAsync(host, a, TenantRole.Owner, false);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(PathFor(fa.Confirmed, false))).StatusCode);
        // A valid guest token remains a guest authorization, independently of a revoked panel membership.
        await AssertPdfAsync(owner, PathFor(fa.Confirmed), fa, fb);
        await DownloadPdfModuleAsync(host, a, false);
        await AssertPdfAsync(ca, PathFor(fa.Confirmed), fa, fb); // PDF onay belgesi her pakette açıktır.
        await AssertPdfAsync(cb, PathFor(fb.Confirmed), fb, fa);
        await DownloadPdfModuleAsync(host, a, true);
        await AssertPdfAsync(ca, PathFor(fa.Confirmed), fa, fb);
        Assert.Equal(before, await DownloadDigestAsync(host));
        await EvidenceAsync("downloads-pdf", new { tenants = 2, realGeneratedPdfsParsed = true,
            ownHotelGuestAndRoomTextVerified = true, foreignTextAbsent = true, turkishAndEnglishVerified = true,
            missingWrongOtherBookingAndForeignHostTokensDenied = true, pendingAndCancelledDenied = true,
            ownerAndStaffAllowedAgencyAndRevokedTokenlessDenied = true, moduleRevocationAndRestoreIsTenantScoped = true,
            noStoreNoReferrerAndAttachmentVerified = true, sourceBusinessDataUnchanged = true,
            visualLayoutAndArabicAcceptanceCompleted = false });
    }

    private static async Task<DownloadFixture> DownloadFixtureAsync(IsolatedSaasHost host, Hotel hotel, string marker, decimal scale)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
        var db = sp.GetRequiredService<ApplicationDbContext>();
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("site_name", marker + "_HOTEL");
        var room = await db.Rooms.SingleAsync(r => r.Id == hotel.Room);
        room.Name = marker + "_ROOM";
        Reservation Booking(string name, int offset, ReservationStatus status, decimal total, decimal paid) => new()
        {
            RoomId = hotel.Room, GuestName = marker + name, GuestEmail = "synthetic@example.test", GuestPhone = "+900000000000",
            CheckInDate = Day.AddDays(offset), CheckOutDate = Day.AddDays(offset + 2), GuestCount = 2,
            Status = status, TotalPrice = total * scale, PaidAmount = paid * scale, Notes = "=1+1"
        };
        var confirmed = Booking("_PRIMARY", 0, ReservationStatus.Confirmed, 1250.50m, 300.50m);
        var pending = Booking("_SECOND", 5, ReservationStatus.Pending, 500, 50);
        var cancelled = Booking("_CANCELLED", 10, ReservationStatus.Cancelled, 100, 0);
        db.Reservations.AddRange(confirmed, pending, cancelled);
        var category = new ExpenseCategory { Name = marker + "_CATEGORY" };
        db.ExpenseCategories.Add(category);
        await db.SaveChangesAsync();
        PaymentEntry Entry(Reservation reservation, decimal amount, DateTime day, PaymentEntryKind kind = PaymentEntryKind.Collection) =>
            new() { ReservationId = reservation.Id, Date = day, Amount = amount * scale, Kind = kind, Method = PaymentMethods.Cash, Note = marker + "_ENTRY" };
        var reversed = Entry(confirmed, 100.25m, Day);
        db.PaymentEntries.AddRange(Entry(confirmed, 300.50m, Day), reversed, Entry(pending, 50, Day.AddDays(-2)));
        await db.SaveChangesAsync();
        var reversal = Entry(confirmed, -100.25m, Day, PaymentEntryKind.Reversal);
        reversal.ReversesEntryId = reversed.Id;
        db.PaymentEntries.Add(reversal);
        db.Expenses.AddRange(new Expense { Date = Day, Amount = 25.25m * scale, Description = marker + "_COST", ExpenseCategoryId = category.Id },
            new Expense { Date = Day.AddDays(-2), Amount = 99 * scale, Description = marker + "_OLD_COST", ExpenseCategoryId = category.Id });
        var language = await db.Languages.SingleAsync(l => l.Code == "en");
        db.Translations.Add(new() { LanguageId = language.Id, Key = "download.same_key", Section = "download_acceptance", Value = marker + "_TRANSLATION" });
        await db.SaveChangesAsync();
        return new(confirmed, pending, cancelled, marker, scale);
    }

    private static async Task DownloadPdfModuleAsync(IsolatedSaasHost host, Hotel hotel, bool enabled)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, null,
            enabled ? [ModuleKeys.PdfConfirmation] : []);
    }

    private static async Task<XLWorkbook> DownloadWorkbookAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        AssertDownloadHeaders(response, XlsxType, ".xlsx");
        return new XLWorkbook(new MemoryStream(await response.Content.ReadAsByteArrayAsync()));
    }

    private static void AssertDownloadHeaders(HttpResponseMessage response, string type, string extension)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(type, response.Content.Headers.ContentType!.MediaType);
        var disposition = response.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.EndsWith(extension, (disposition.FileNameStar ?? disposition.FileName)!.Trim('"'));
        Assert.True(response.Headers.CacheControl?.NoStore == true, "Private downloads must be marked no-store.");
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    private static string WorkbookText(XLWorkbook workbook) => string.Join("\n", workbook.Worksheets.SelectMany(s => s.CellsUsed()).Select(c => c.GetString()));

    private static decimal SummaryAmount(IXLWorksheet sheet, string label) =>
        sheet.RowsUsed().Single(r => r.Cell(1).GetString() == label).Cell(4).GetValue<decimal>();

    private static void AssertReservationRows(XLWorkbook workbook, DownloadFixture own, Reservation[] expected)
    {
        var sheet = Assert.Single(workbook.Worksheets);
        Assert.Equal("Rezervasyonlar", sheet.Name);
        Assert.Equal(expected.Length + 1, sheet.LastRowUsed()!.RowNumber());
        Assert.Equal(expected.Select(r => r.Id).Order(), sheet.RowsUsed().Skip(1).Select(r => r.Cell(1).GetValue<int>()).Order());
        foreach (var r in sheet.RowsUsed().Skip(1))
        {
            var reservation = expected.Single(e => e.Id == r.Cell(1).GetValue<int>());
            Assert.Equal(reservation.GuestName, r.Cell(2).GetString());
            Assert.Equal("101", r.Cell(5).GetString());
            Assert.Equal(reservation.CheckInDate, r.Cell(8).GetDateTime());
            Assert.Equal(2, r.Cell(10).GetValue<int>());
            Assert.Equal(reservation.TotalPrice, r.Cell(15).GetValue<decimal>());
            Assert.Equal(reservation.PaidAmount, r.Cell(16).GetValue<decimal>());
            Assert.Equal(reservation.TotalPrice - reservation.PaidAmount, r.Cell(17).GetValue<decimal>());
            Assert.Equal("=1+1", r.Cell(19).GetString());
            Assert.False(r.Cell(19).HasFormula);
        }
        Assert.Equal(expected.Sum(r => r.TotalPrice), sheet.RowsUsed().Skip(1).Sum(r => r.Cell(15).GetValue<decimal>()));
    }

    private static async Task AssertPdfAsync(HttpClient client, string path, DownloadFixture own, DownloadFixture foreign)
    {
        using var response = await client.GetAsync(path);
        AssertDownloadHeaders(response, "application/pdf", ".pdf");
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        using var pdf = PdfDocument.Open(await response.Content.ReadAsByteArrayAsync());
        Assert.InRange(pdf.NumberOfPages, 1, 3);
        var text = string.Join("\n", pdf.GetPages().Select(page => ContentOrderTextExtractor.GetText(page)));
        Assert.Contains(own.Marker + "_HOTEL", text);
        Assert.Contains(own.Marker + "_ROOM", text);
        Assert.Contains(own.Confirmed.GuestName, text);
        Assert.DoesNotContain(foreign.Marker, text);
    }

    private static async Task<string> DownloadDigestAsync(IsolatedSaasHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var reservations = await db.Reservations.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.GuestName, r.Status, r.PaidAmount, r.TotalPrice, r.GuestAccessToken, r.Notes, r.UpdatedAt }).ToListAsync();
        var entries = await db.PaymentEntries.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.ReservationId, r.Date, r.Amount, r.Kind, r.ReversesEntryId, r.UpdatedAt }).ToListAsync();
        var expenses = await db.Expenses.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.Date, r.Amount, r.Description, r.UpdatedAt }).ToListAsync();
        var translations = await db.Translations.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.Key, r.Value, r.Section, r.UpdatedAt }).ToListAsync();
        var rooms = await db.Rooms.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.TenantId, r.Name, r.RoomCode, r.UpdatedAt }).ToListAsync();
        var settings = await db.SiteSettings.IgnoreQueryFilters().AsNoTracking().OrderBy(r => r.TenantId).ThenBy(r => r.Key)
            .Select(r => new { r.TenantId, r.Key, r.Value, r.UpdatedAt }).ToListAsync();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { reservations, entries, expenses, translations, rooms, settings }))));
    }
}
