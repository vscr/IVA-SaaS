using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 26.11.2026 — Doluluk Takvimi gün bilgi penceresi (/Admin/Calendar/ReservationSheet): Bugün önizlemesinin kısmi görünümleri
// takvim kipinde. Paket, Toplam / Ödenen / Kalan (dashboard.finance), ek hizmet, kiracı yalıtımı, ön büro ve HTML kodlama.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task CalendarReservationSheetShowsPackageAndAmountsWithinTenantAndHidesAmountsAndEditingFromStaff()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "cal-sheet-a"); var b = await HotelAsync(host, "cal-sheet-b");
        const string evil = "<img src=x onerror=alert(1)>";
        int single, legacy, group, foreign;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var extra = new ExtraService { Name = "Transfer", IsActive = true, PricingType = ExtraServicePricingType.FixedPerReservation };
            db.ExtraServices.Add(extra); await db.SaveChangesAsync();

            var row = ReadStay(a.Room, Day, "Guest " + evil, ReservationStatus.Confirmed);
            row.RatePlanName = "Esnek " + evil; row.BoardType = BoardType.BedAndBreakfast; row.BreakfastIncluded = true;
            row.Notes = "Note " + evil; row.ChildCount = 1; row.ChildAges = "5"; row.PaidAmount = 100.25m;
            row.ExtraServices = [new() { ExtraServiceId = extra.Id, ExtraServiceName = "Transfer", Price = 50, TotalAmount = 50, PricingType = ExtraServicePricingType.FixedPerReservation }];
            var old = ReadStay(a.Room, Day.AddDays(5), "Legacy breakfast", ReservationStatus.Confirmed); old.BreakfastIncluded = true;
            var first = ReadStay(a.Room, Day.AddDays(10), "Group first", ReservationStatus.Confirmed, group: "GRP-CAL-SHEET");
            var second = ReadStay(a.Room, Day.AddDays(10), "Group second", ReservationStatus.Confirmed, group: "GRP-CAL-SHEET");
            db.Reservations.AddRange(row, old, first, second); await db.SaveChangesAsync();
            single = row.Id; legacy = old.Id; group = first.Id;
        }
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(b.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(); var row = ReadStay(b.Room, Day, "FOREIGN SHEET", ReservationStatus.Confirmed);
            db.Reservations.Add(row); await db.SaveChangesAsync(); foreign = row.Id;
        }
        var before = await ReadDigest(host);
        string Sheet(int id) => $"/Admin/Calendar/ReservationSheet?id={id}";

        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        using (var response = await owner.GetAsync(Sheet(single)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var html = await response.Content.ReadAsStringAsync(); var text = WebUtility.HtmlDecode(html);
            Assert.DoesNotContain(evil, html);                                  // ad, not ve plan adı kodlanır
            Assert.Contains("Guest " + evil, text); Assert.Contains("Note " + evil, text);
            Assert.Contains("Oda + Kahvaltı · Esnek " + evil, text);
            Assert.Contains("<dt>Paket</dt>", html);
            foreach (var label in new[] { "<dt>Toplam</dt>", "<dt>Ödenen</dt>", "<dt>Kalan</dt>" }) Assert.Contains(label, text);
            foreach (var amount in new[] { "₺500,50", "₺100,25", "₺400,25" }) Assert.Contains(amount, text);
            Assert.Contains("2 yetişkin + 1 çocuk (5 yaş)", text);
            Assert.Contains("Transfer × 1 · ₺50,00", text);
            Assert.Contains("Rezervasyonu Gör", text);
            Assert.Contains("data-sheet-action=\"quick-edit\"", html);
            Assert.DoesNotContain("data-approve", html);
            Assert.DoesNotContain("onclick", html);
        }
        Assert.Contains("Kahvaltı dahil (eski kayıt)", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, Sheet(legacy))));
        var grouped = await IsolatedSaasHost.PageAsync(owner, Sheet(group));
        Assert.Equal(2, Regex.Matches(grouped, "data-group-room=").Count);
        Assert.Contains("Grup rezervasyonu · 2 oda", WebUtility.HtmlDecode(grouped));
        Assert.Contains("data-sheet-action=\"quick-edit\"", grouped);
        Assert.DoesNotContain("data-approve", grouped);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Sheet(foreign))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Sheet(int.MaxValue))).StatusCode);

        // Ön büro: pencereyi görür; tutar (dashboard.finance) ve Hızlı Düzenle yok.
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        var staff = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, Sheet(single)));
        Assert.Contains("Oda + Kahvaltı · Esnek", staff);
        Assert.Contains("Rezervasyonu Gör", staff);
        foreach (var hidden in new[] { "<dt>Toplam</dt>", "<dt>Ödenen</dt>", "<dt>Kalan</dt>", "500,50", "data-sheet-action=" })
            Assert.DoesNotContain(hidden, staff);
        var staffGroup = await IsolatedSaasHost.PageAsync(owner, Sheet(group));
        Assert.DoesNotContain("Toplam", staffGroup); Assert.DoesNotContain("data-sheet-action=", staffGroup);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(Sheet(foreign))).StatusCode);
        var calendar = await IsolatedSaasHost.PageAsync(owner, "/Admin/Calendar");
        Assert.DoesNotContain("openBulkBlock()", calendar);

        using var anonymous = host.Client(a.Host); using var challenged = await anonymous.GetAsync(Sheet(single)); AssertLoginChallenge(challenged);
        Assert.Equal(before, await ReadDigest(host));
    }
}
