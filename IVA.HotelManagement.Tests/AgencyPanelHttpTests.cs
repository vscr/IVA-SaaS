using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Acente A-a (16.11.2026) HTTP turu, yerel PostgreSQL ile (IVA_RUN_SQL_TESTS=1): tek "Acenteler" sayfası.
//   • Menüde tek "Acenteler" + bekleyen sayacı; eski adresler (Approvals?highlightId=, Edit/{id}, Create) yeni adrese gider.
//   • Onay bölümü yalnız acente talebi; eski sürümle red/onay yapılmaz; red talebi iptal eder; grup tek seferde onaylanır.
//   • Yerinde kayıt (X-Partial-Submit) çalışma alanı parçasını ve bildirimi döndürür.
//   • Liste özeti ve ekstre toplamları (kısmi ödeme, iptal); rezervasyonu olan acente silinmez; ilk kullanıcıyla yeni acente.
//   • Kiracı ayrımı: B otelinin acentesi/talebi/ekstresi A'dan açılmaz (404). Staff sayfaya giremez.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AgencyPanelSinglePageApprovalsStatementRedirectsAndIsolation()
    {
        var notifications = new AgencyNotices();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        {
            services.AddSingleton<IReservationNotificationService>(notifications);
            services.AddSingleton(NotificationDeliveryTests.Stub.For<IMailConfigurationService>(_ => Task.FromResult(new SmtpSettings { AdminEmail = "synthetic@example.test" })));
        });
        var a = await HotelAsync(host, "agency-panel-a"); var b = await HotelAsync(host, "agency-panel-b");
        await EnableAgencyAsync(host, a); await EnableAgencyAsync(host, b);
        var agency = await SeedAgencyAsync(host, a, "Synthetic Panel A", "0000000041", 700, false);
        var foreign = await SeedAgencyAsync(host, b, "Synthetic Panel B", "0000000042", 700, true);

        int single, groupFirst, groupSecond, web, confirmed, cancelled;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var second = new Room { Name = "Synthetic second", RoomCode = "102", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
            db.Rooms.Add(second);
            await db.SaveChangesAsync();
            Reservation Row(int room, string guest, int offset, ReservationStatus status, decimal total, decimal paid, int? agencyId = null, string? group = null) => new()
            {
                AgencyId = agencyId ?? agency.Id, RoomId = room, GuestName = guest, GuestCount = 2, CheckInDate = Day.AddDays(offset),
                CheckOutDate = Day.AddDays(offset + 2), Status = status, Source = ReservationSources.Agency, PaymentMethod = PaymentMethods.Cash,
                TotalPrice = total, PaidAmount = paid, ExternalId = group,
                Notes = "Acente rezervasyonu: Synthetic Panel A — Yapan: Synthetic Agent (0000000041) — Synthetic note"
            };
            var rows = new[]
            {
                Row(a.Room, "Synthetic Single", 0, ReservationStatus.Pending, 1500, 0),
                Row(a.Room, "Synthetic Group One", 10, ReservationStatus.Pending, 1000, 0, group: "GRP-PANEL-1"),
                Row(second.Id, "Synthetic Group Two", 10, ReservationStatus.Pending, 1000, 0, group: "GRP-PANEL-1"),
                Row(a.Room, "Synthetic Confirmed", 20, ReservationStatus.Confirmed, 3000, 1000),
                Row(second.Id, "Synthetic Cancelled", 20, ReservationStatus.Cancelled, 2000, 500)
            };
            var webRow = new Reservation { RoomId = second.Id, GuestName = "Synthetic Web Pending", GuestCount = 2, CheckInDate = Day.AddDays(30),
                CheckOutDate = Day.AddDays(31), Status = ReservationStatus.Pending, Source = ReservationSources.Direct,
                PaymentMethod = PaymentMethods.BankTransfer, TotalPrice = 1000 };
            db.Reservations.AddRange(rows); db.Reservations.Add(webRow);
            await db.SaveChangesAsync();
            db.PaymentEntries.Add(new PaymentEntry { ReservationId = rows[3].Id, Date = Day.AddDays(-2), Amount = 1000, Kind = PaymentEntryKind.Collection });
            db.PaymentEntries.Add(new PaymentEntry { ReservationId = rows[4].Id, Date = Day.AddDays(-3), Amount = 500, Kind = PaymentEntryKind.Collection });
            await db.SaveChangesAsync();
            (single, groupFirst, groupSecond, confirmed, cancelled, web) = (rows[0].Id, rows[1].Id, rows[2].Id, rows[3].Id, rows[4].Id, webRow.Id);
        }

        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        const string page = "/Admin/Agency";

        // 1) Tek sayfa, tek menü öğesi + sayaç; yalnız acente talepleri.
        var raw = await IsolatedSaasHost.PageAsync(owner, page);
        var html = WebUtility.HtmlDecode(raw);
        Assert.Contains("data-partial-page=\"admin-agency\"", raw);
        Assert.Matches("data-menu-badge=\"Agencies\"[^>]*>3<", raw);
        Assert.DoesNotContain("Bekleyen Acente Onayları", html);
        Assert.DoesNotContain("/Admin/ReservationManagement/Approvals\"", raw);
        Assert.Contains("Synthetic Single", html); Assert.Contains("Synthetic Group Two", html);
        Assert.Contains("Synthetic Agent (0000000041)", html); Assert.Contains("Synthetic note", html);
        Assert.DoesNotContain("Synthetic Web Pending", html);
        Assert.DoesNotContain("Synthetic Panel B", html);
        // Liste özeti: açık bakiye = 3000 − 1000 (beklemede ve iptal bakiye doğurmaz).
        Assert.Contains("₺2.000", html);

        // 2) Eski adresler (§2.3).
        await AssertRedirect(owner, $"/Admin/ReservationManagement/Approvals?highlightId={single}", $"/Admin/Agency?highlight={single}");
        await AssertRedirect(owner, "/Admin/ReservationManagement/Approvals", "/Admin/Agency");
        await AssertRedirect(owner, $"/Admin/Agency/Edit/{agency.Id}", $"/Admin/Agency?id={agency.Id}");
        await AssertRedirect(owner, "/Admin/Agency/Create", "/Admin/Agency?new=1");
        Assert.Matches($"class=\"agency-request is-highlighted\" id=\"request-{single}\"", await IsolatedSaasHost.PageAsync(owner, $"/Admin/Agency?highlight={single}"));
        Assert.Contains("Yeni acente", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Agency?new=1")));

        // 3) Eski sürümle red yapılmaz; talep beklemede kalır.
        var stale = VersionOf(raw, single);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Reservations.SingleAsync(r => r.Id == single)).TotalPrice = 1600;
            await db.SaveChangesAsync();
        }
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/Agency/Reject", new() { ["id"] = single.ToString(), ["version"] = stale }))
        {
            Assert.Equal(HttpStatusCode.Redirect, rejected.StatusCode);
            Assert.Equal($"/Admin/Agency?highlight={single}", rejected.Headers.Location!.OriginalString);
        }
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, a, single));
        Assert.Contains("Talep bu sayfa açıldıktan sonra değişti", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, $"/Admin/Agency?highlight={single}")));
        using (var noVersion = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/Agency/Reject", new() { ["id"] = single.ToString() }))
            Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);

        // 4) Güncel sürümle red (yerinde kayıt): talep iptal, yanıt çalışma alanı parçası + bildirim.
        var current = await IsolatedSaasHost.PageAsync(owner, page);
        using (var rejected = await PartialPostAsync(owner, current, "/Admin/Agency/Reject", new() { ["id"] = single.ToString(), ["version"] = VersionOf(current, single) }))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var body = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Contains("data-partial-page=\"admin-agency\"", body);
            Assert.Contains("data-toast-data", body);
            Assert.Contains("reddedildi", body);
            Assert.DoesNotContain("<html", body);
        }
        Assert.Equal(ReservationStatus.Cancelled, await StatusAsync(host, a, single));

        // 5) Grup tek seferde onaylanır; web bekleyen rezervasyonu bu yoldan onaylanmaz.
        current = await IsolatedSaasHost.PageAsync(owner, page);
        using (var approved = await PartialPostAsync(owner, current, "/Admin/Agency/Approve", new() { ["id"] = groupFirst.ToString(), ["version"] = VersionOf(current, groupFirst) }))
        {
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            Assert.Contains("onaylandı", WebUtility.HtmlDecode(await approved.Content.ReadAsStringAsync()));
        }
        Assert.Equal(ReservationStatus.Confirmed, await StatusAsync(host, a, groupFirst));
        Assert.Equal(ReservationStatus.Confirmed, await StatusAsync(host, a, groupSecond));
        using (var notAgency = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/Agency/Approve", new() { ["id"] = web.ToString(), ["version"] = "x" }))
            Assert.Equal(HttpStatusCode.Redirect, notAgency.StatusCode);
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, a, web));
        var empty = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, page));
        Assert.Contains("Bekleyen acente talebi yok", empty);
        Assert.DoesNotMatch("data-menu-badge=\"Agencies\"", empty);

        // 6) Ekstre: 3000/1000/2000 + iptal 500/500/0 + grup 2×1000 (ödenmemiş) + reddedilen 0.
        var statementPage = $"/Admin/Agency?id={agency.Id}&tab=ekstre&from={Day.AddDays(-1):yyyy-MM-dd}&to={Day.AddDays(40):yyyy-MM-dd}";
        var statement = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, statementPage));
        Assert.Contains("data-total=\"amount\">₺5.500,00<", statement);
        Assert.Contains("data-total=\"paid\">₺1.500,00<", statement);
        Assert.Contains("data-total=\"remaining\">₺4.000,00<", statement);
        Assert.Contains($"data-statement-row=\"{confirmed}\"", statement);
        Assert.Contains($"data-statement-row=\"{cancelled}\"", statement);
        Assert.Contains($"Tahsilat {Day.AddDays(-2):dd.MM.yyyy}", statement);
        Assert.DoesNotContain("Synthetic Web Pending", statement);

        // 7) Rezervasyonu olan acente silinmez; ilk kullanıcıyla yeni acente tek adımda, sonra fiyat sekmesi.
        using (var delete = await IsolatedSaasHost.PostAsync(owner, $"/Admin/Agency?id={agency.Id}", $"/Admin/Agency/Delete/{agency.Id}", new()))
            Assert.Equal(HttpStatusCode.Redirect, delete.StatusCode);
        using (var created = await IsolatedSaasHost.PostAsync(owner, "/Admin/Agency?new=1", "/Admin/Agency/Create", new()
        {
            ["Name"] = "Synthetic New", ["IsActive"] = "true", ["userName"] = "Synthetic First", ["userPhone"] = "0000000043", ["userPassword"] = IsolatedSaasHost.Password
        }))
        {
            Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
            Assert.Matches(@"^/Admin/Agency\?id=\d+&tab=fiyat$", created.Headers.Location!.OriginalString);
        }
        using (var weak = await IsolatedSaasHost.PostAsync(owner, "/Admin/Agency?new=1", "/Admin/Agency/Create", new()
        {
            ["Name"] = "Synthetic Weak", ["IsActive"] = "true", ["userName"] = "Synthetic Weak", ["userPhone"] = "0000000044", ["userPassword"] = "short"
        }))
            Assert.Equal(HttpStatusCode.OK, weak.StatusCode);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.True(await db.Agencies.AnyAsync(g => g.Id == agency.Id));
            var created = await db.Agencies.Include(g => g.Users).SingleAsync(g => g.Name == "Synthetic New");
            Assert.Equal("0000000043", Assert.Single(created.Users).Phone);
            Assert.False(await db.Agencies.AnyAsync(g => g.Name == "Synthetic Weak"));
        }

        // 8) Kiracı ayrımı: B'nin acentesi, ekstresi ve talebi A'dan açılmaz.
        using (var other = await owner.GetAsync($"/Admin/Agency?id={foreign.Id}")) Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var other = await owner.GetAsync($"/Admin/Agency?id={foreign.Id}&tab=ekstre")) Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var other = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/Agency/Approve", new() { ["id"] = foreign.Reservation.ToString(), ["version"] = "x" }))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var other = await IsolatedSaasHost.PostAsync(owner, page, "/Admin/Agency/Reject", new() { ["id"] = foreign.Reservation.ToString(), ["version"] = "x" }))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using (var other = await IsolatedSaasHost.PostAsync(owner, page, $"/Admin/Agency/Delete/{foreign.Id}", new()))
            Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(ReservationStatus.Pending, await StatusAsync(host, b, foreign.Reservation));

        // 9) Staff sayfaya ve onaya giremez.
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await owner.GetAsync(page)) Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.DoesNotContain("/Admin/Agency\"", await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar"));
    }

    private static async Task AssertRedirect(HttpClient client, string from, string to)
    {
        using var response = await client.GetAsync(from);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(to, response.Headers.Location!.OriginalString);
    }

    private static string VersionOf(string html, int id)
    {
        var match = Regex.Match(html, $"name=\"id\" value=\"{id}\" />\\s*<input type=\"hidden\" name=\"version\" value=\"([^\"]*)\"");
        Assert.True(match.Success, $"#{id} onay kartı bulunamadı");
        return match.Groups[1].Value;
    }

    private static async Task<HttpResponseMessage> PartialPostAsync(HttpClient client, string pageHtml, string action, Dictionary<string, string> form)
    {
        form["__RequestVerificationToken"] = IsolatedSaasHost.Input(pageHtml, "__RequestVerificationToken");
        using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        request.Headers.Add("X-Partial-Submit", "1");
        return await client.SendAsync(request);
    }
}
