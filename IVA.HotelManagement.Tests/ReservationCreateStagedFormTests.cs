using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 14.11.2026 (Panel sadeleştirme #5): Yeni Rezervasyon telefonda adımlı. Önce oda + tarih (+ kişi), hemen altında kısa
// müsaitlik/fiyat sonucu (CalculatePrice; doluysa çakışan tarihler), sonra misafir; ödeme, fiyat planı, durum/kaynak ve not
// katlı bölümlerde. Özet + "Rezervasyonu oluştur" ekranın altında sabit. Sunucu hatası olan katlı bölüm açık gelir.
// Saf yardımcıların davranışı Node ile ayrıca çalıştırılır:
//     node --test IVA.HotelManagement.Tests/js/reservation-create.test.js
public sealed class ReservationCreateStagedFormTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));
    private static string View => Read("Views", "Admin", "Reservations", "Create.cshtml");

    [Fact]
    public void StepsComeInOrderStayThenGuestThenFoldedDetails()
    {
        var view = View;
        int At(string text)
        {
            var index = view.IndexOf(text, StringComparison.Ordinal);
            Assert.True(index >= 0, "Bulunamadı: " + text);
            return index;
        }
        // 14.11.2026 çok odalı: 1 · Tarihler (ortak), 2 · Odalar (kart başına kişi, durum, tutar), 3 · Misafir, 4 · Ayrıntılar.
        var order = new[]
        {
            "data-step=\"dates\"", "asp-for=\"CheckInDate\"", "asp-for=\"CheckOutDate\"",
            "data-step=\"rooms\"", "id=\"roomCards\"", "id=\"roomChips\"", "id=\"roomCardTemplate\"",
            "data-step=\"guest\"", "asp-for=\"GuestName\"", "asp-for=\"GuestPhone\"", "asp-for=\"GuestEmail\"",
            "data-section=\"payment\"", "asp-for=\"PaymentMethod\"", "asp-for=\"PaidAmount\"",
            "data-section=\"plan\"", "asp-for=\"RatePlanId\"", "data-section=\"status\"", "asp-for=\"Status\"", "asp-for=\"Source\"",
            "data-section=\"notes\"", "asp-for=\"Notes\"", "class=\"rc-side\"", "id=\"submitBtnSide\"",
            "id=\"createBar\"", "id=\"submitBtn\"", "</form>"
        }.Select(At).ToList();
        Assert.Equal(order.OrderBy(i => i), order);
        // Oda kartında kişi, canlı durum ve tutar (tek odada eski alan adları).
        var card = view[view.IndexOf("async Task RoomCard(", StringComparison.Ordinal)..view.IndexOf("@section Styles", StringComparison.Ordinal)];
        foreach (var part in new[] { "name=\"@(prefix)RoomId\"", "name=\"@(prefix)GuestCount\"", "name=\"@(prefix)ChildCount\"",
                     "data-child-ages-area", "data-room-status", "name=\"@(prefix)TotalPrice\"", "data-remove-room" })
            Assert.Contains(part, card);
        // Katlı bölümler yalnız kendi alanlarında hata varsa açık gelir.
        Assert.Contains("data-section=\"payment\" @(paymentOpen ? \"open\" : null)", view);
        Assert.Contains("var paymentOpen = HasError(\"PaymentMethod\", \"Currency\", \"PaidAmount\");", view);
        Assert.Contains("var planOpen = HasError(\"RatePlanId\");", view);
        Assert.Contains("var statusOpen = HasError(\"Status\", \"Source\");", view);
        Assert.Contains("var notesOpen = HasError(\"Notes\");", view);
        // Vazgeç de geldiği filtreli listeye döner; sayfa stili ayrı dosyada.
        Assert.Contains("<a href=\"@returnUrl\" class=\"btn btn-sm btn-admin-outline\">Vazgeç</a>", view);
        Assert.DoesNotContain("href=\"/Admin/ReservationManagement\"", view);
        Assert.Contains("~/css/pages/admin-reservation-create.css", view);
    }

    [Fact]
    public void ScriptOpensAFoldedSectionOnInvalidAndShowsConflicts()
    {
        var script = Read("wwwroot", "js", "reservation-create.js");
        Assert.Contains("const section = event.target.closest('details');", script);
        Assert.Contains("if (section && !section.open) section.open = true;", script);
        Assert.Contains("conflictText(data.conflicts)", script);
        // Önerilen fiyat ön ödemeye dokunmaz.
        Assert.DoesNotContain("paid.value =", script);
        var css = Read("wwwroot", "css", "pages", "admin-reservation-create.css");
        Assert.Matches(@"\.rc-bar \{[^}]*position: fixed;", css);
        // Masaüstünde iki sütun (form + özet kartı), alttaki çubuk yerine sağdaki kart.
        Assert.Matches(@"@media \(min-width: 992px\) \{[\s\S]*grid-template-columns: minmax\(0, 1fr\) 320px;[\s\S]*\.rc-bar \{ display: none; \}", css);
    }

    private sealed record Hotel(Guid Id, string Host, string Email, int Room);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FormRendersStepsAndOpensOnlyTheSectionWithAnErrorAndQuoteListsConflicts()
    {
        await using var host = await IsolatedSaasHost.StartAsync();
        var hotel = await HotelAsync(host, "adimli-rez");
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);
        const string create = "/Admin/ReservationManagement/Create";

        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, create));
        Assert.DoesNotMatch("<details[^>]*\\bopen\\b", html);
        Assert.Matches("<form[^>]*id=\"createForm\"[\\s\\S]*id=\"submitBtn\"[\\s\\S]*</form>", html);
        Assert.Contains("Rezervasyonu oluştur", html);

        // Uzun not: yalnız Not bölümü açık gelir, girilen değerler korunur.
        var form = new Dictionary<string, string>
        {
            ["RoomId"] = hotel.Room.ToString(), ["CheckInDate"] = DateTime.Today.AddDays(60).ToString("yyyy-MM-dd"),
            ["CheckOutDate"] = DateTime.Today.AddDays(62).ToString("yyyy-MM-dd"), ["GuestName"] = "Adımlı Misafir",
            ["GuestPhone"] = "05551112233", ["GuestCount"] = "2", ["ChildCount"] = "0", ["Source"] = ReservationSources.Direct,
            ["PaymentMethod"] = PaymentMethods.Cash, ["Status"] = ((int)ReservationStatus.Confirmed).ToString(),
            ["Currency"] = "TL", ["TotalPrice"] = "2000", ["PaidAmount"] = "0", ["Notes"] = new string('ş', 1001)
        };
        using (var rejected = await IsolatedSaasHost.PostAsync(owner, create, create, form))
        {
            Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
            var page = WebUtility.HtmlDecode(await rejected.Content.ReadAsStringAsync());
            Assert.Matches("<details class=\"rc-section\" id=\"reservation-create-notes\" data-section=\"notes\" open>", page);
            Assert.DoesNotMatch("data-section=\"(payment|plan|status)\" open", page);
            Assert.Equal("Adımlı Misafir", IsolatedSaasHost.Input(page, "GuestName"));
            Assert.Equal("2000", IsolatedSaasHost.Input(page, "TotalPrice"));
            Assert.Contains("Notlar en fazla 1000 karakter olabilir.", page);
        }

        // Kayıt; aynı odaya çakışan tarih sorulunca kısa sonuç için çakışan kaydın tarihleri döner.
        form["Notes"] = "";
        using (var saved = await IsolatedSaasHost.PostAsync(owner, create, create, form))
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var quote = await JsonAsync(owner, $"/Admin/ReservationManagement/CalculatePrice?roomId={hotel.Room}" +
            $"&checkIn={DateTime.Today.AddDays(61):yyyy-MM-dd}&checkOut={DateTime.Today.AddDays(64):yyyy-MM-dd}&guestCount=2");
        Assert.True(quote.GetProperty("success").GetBoolean());
        Assert.False(quote.GetProperty("available").GetBoolean());
        var conflict = Assert.Single(quote.GetProperty("conflicts").EnumerateArray());
        Assert.Equal(DateTime.Today.AddDays(60).ToString("yyyy-MM-dd"), conflict.GetProperty("checkIn").GetString());
        Assert.Equal(DateTime.Today.AddDays(62).ToString("yyyy-MM-dd"), conflict.GetProperty("checkOut").GetString());
        Assert.Equal(2, conflict.EnumerateObject().Count()); // yalnız tarih; misafir bilgisi dönmez

        var free = await JsonAsync(owner, $"/Admin/ReservationManagement/CalculatePrice?roomId={hotel.Room}" +
            $"&checkIn={DateTime.Today.AddDays(62):yyyy-MM-dd}&checkOut={DateTime.Today.AddDays(64):yyyy-MM-dd}&guestCount=2");
        Assert.True(free.GetProperty("available").GetBoolean());
        Assert.Empty(free.GetProperty("conflicts").EnumerateArray());
    }

    private static async Task<JsonElement> JsonAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static async Task<Hotel> HotelAsync(IsolatedSaasHost host, string slug)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var result = await sp.GetRequiredService<TenantOnboardingService>().CreateAsync(
            slug, "Synthetic " + slug, slug + "@example.test", IsolatedSaasHost.Password, "Synthetic Owner");
        var catalog = sp.GetRequiredService<TenantCatalogService>();
        var domain = await catalog.AddDomainAsync(result.Tenant.Id, slug + ".localhost");
        await catalog.VerifyDomainAsync(result.Tenant.Id, domain.Id);
        await catalog.SetActiveAsync(result.Tenant.Id, true);
        await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(result.Tenant.Id);
        await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("setup_completed", "true");
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var room = new Room { Name = "Synthetic " + slug, RoomCode = "101", IsActive = true, Capacity = 2, BaseGuestCount = 2, BasePrice = 1000 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();
        return new(result.Tenant.Id, domain.Host, slug + "@example.test", room.Id);
    }
}
