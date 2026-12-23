using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 (panel-fix3): Misafirler ve Giderler listesi kuruşu yuvarlamaz (MoneyFormat.N2: 1.000,25); Giderler sayfa
// bağlantıları filtre değerlerini URL kodlar (arama metnindeki &, #, boşluk ve Türkçe harf sonraki sayfada aynı kalır);
// Çeviriler sayfasının bölüm seçicisi satır içi onchange yerine ortak auto-submit.js ile gönderilir.
public sealed class PanelMoneyAndPagingSourceTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    [Fact]
    public void PanelMoneyViewsUseKurusFormatAndExpensePagingEncodesFilters()
    {
        foreach (var view in new[] { "Guests/Index.cshtml", "Expenses/Index.cshtml", "Agency/_AgencyApprovals.cshtml", "Agency/_AgencyDrawer.cshtml",
                     "Agency/_AgencyStatement.cshtml", "Agency/_AgencyWorkspace.cshtml", "Dashboard/_GroupReservationPreview.cshtml",
                     "Dashboard/_ReservationPreview.cshtml", "Reservations/_ReservationListPartial.cshtml", "Reservations/Detail.cshtml",
                     "RoomManagement/Edit.cshtml", "RoomManagement/Index.cshtml" })
        {
            var text = Read(["Views", "Admin", .. view.Split('/')]);
            Assert.DoesNotContain("ToString(\"N0\"", text);
            Assert.Contains("MoneyFormat.N2(", text);
        }
        var expenses = Read("Views", "Admin", "Expenses", "Index.cshtml");
        Assert.DoesNotContain("SearchTerm=@filter", expenses);
        Assert.Contains("Uri.EscapeDataString(term)", expenses);
        Assert.Equal(3, Regex.Matches(expenses, "href=\"@PageUrl\\(").Count);
    }

    [Fact]
    public void TranslationSectionPickerHasNoInlineHandlerAndLoadsAutoSubmit()
    {
        var text = Read("Views", "Admin", "Translation", "Index.cshtml");
        Assert.DoesNotMatch(new Regex(@"\son[a-z]+="), text);
        Assert.Contains("<select name=\"section\" class=\"form-select form-select-sm\" data-auto-submit>", text);
        Assert.Contains("<script src=\"~/js/pages/auto-submit.js\" asp-append-version=\"true\"></script>", text);
        Assert.Contains("Uri.EscapeDataString(Model.FilterSection)", text);
        Assert.True(File.Exists(Path.Combine(Web, "wwwroot", "js", "pages", "auto-submit.js")));
    }
}

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelGuestAndExpenseListsShowKurusAndExpensePagingKeepsEncodedFilters()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "money-paging");
        const string term = "çay & şeker #ğü";
        var today = DateTime.Today;
        int category, other;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var office = new ExpenseCategory { Name = "Ofis", SortOrder = 10, IsActive = true };
            var kitchen = new ExpenseCategory { Name = "Mutfak", SortOrder = 20, IsActive = true };
            db.AddRange(office, kitchen);
            await db.SaveChangesAsync();
            category = office.Id; other = kitchen.Id;
            // 25 eşleşen kayıt (iki sayfa); filtre korunmazsa sonraki sayfaya eşleşmeyen üç kayıt da girer.
            for (var i = 0; i < 25; i++)
                db.Expenses.Add(new Expense { Date = today.AddDays(-(i % 20)), Amount = 1000.25m, Description = $"Ofis {term} {i:00}", ExpenseCategoryId = category });
            db.Expenses.Add(new Expense { Date = today.AddDays(-2), Amount = 7, Description = "BAŞKA KATEGORİ " + term, ExpenseCategoryId = other });
            db.Expenses.Add(new Expense { Date = today.AddDays(-60), Amount = 7, Description = "ESKİ TARİH " + term, ExpenseCategoryId = category });
            db.Expenses.Add(new Expense { Date = today.AddDays(-3), Amount = 7, Description = "ÇAY ŞEKER AYRI", ExpenseCategoryId = category });
            db.Reservations.Add(new Reservation
            {
                RoomId = hotel.Room, GuestName = "Kuruş Misafiri", GuestPhone = "+90 555 765 4321", GuestCount = 2,
                CheckInDate = today.AddDays(-10), CheckOutDate = today.AddDays(-8), TotalPrice = 1000.25m, PaidAmount = 1000.25m,
                Status = ReservationStatus.CheckedOut, Source = ReservationSources.Direct, Currency = "TL"
            });
            await db.SaveChangesAsync();
        }
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        var guests = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, "/Admin/Guest"));
        Assert.Contains("Kuruş Misafiri", guests);
        Assert.Contains("₺1.000,25", guests); Assert.DoesNotContain("₺1.000<", guests);

        var from = today.AddDays(-30).ToString("yyyy-MM-dd"); var to = today.ToString("yyyy-MM-dd");
        var encoded = Uri.EscapeDataString(term);
        Assert.Equal("%C3%A7ay%20%26%20%C5%9Feker%20%23%C4%9F%C3%BC", encoded);
        var first = await IsolatedSaasHost.PageAsync(owner, $"/Admin/Expense?SearchTerm={encoded}&ExpenseCategoryId={category}&DateFrom={from}&DateTo={to}");
        var firstText = WebUtility.HtmlDecode(first);
        Assert.Contains("Toplam 25 gider kaydı", firstText);
        Assert.Contains("₺1.000,25", firstText); Assert.DoesNotContain("₺1.000<", firstText);
        Assert.Contains("₺20.005,00", firstText);      // sayfa toplamı: 20 × 1.000,25
        Assert.Contains("₺25.006,25", firstText);      // genel toplam: 25 × 1.000,25
        var expected = $"/Admin/Expense?Page=2&SearchTerm={encoded}&ExpenseCategoryId={category}&DateFrom={from}&DateTo={to}";
        var links = Regex.Matches(first, "class=\"page-link\" href=\"([^\"]+)\"").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();
        Assert.Contains(expected, links);
        Assert.All(links, link => { Assert.DoesNotContain(" ", link); Assert.DoesNotContain("#", link); Assert.Contains("SearchTerm=" + encoded + "&", link); });

        var second = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, expected));
        Assert.Contains("Toplam 25 gider kaydı", second);
        Assert.Contains($"value=\"{term}\"", second);
        Assert.Equal(5, Regex.Matches(second, Regex.Escape("Ofis " + term)).Count);
        foreach (var excluded in new[] { "BAŞKA KATEGORİ", "ESKİ TARİH", "ÇAY ŞEKER AYRI" }) Assert.DoesNotContain(excluded, second);
        Assert.Contains("₺5.001,25", second);         // ikinci sayfa toplamı: 5 × 1.000,25
        Assert.Contains($"href=\"/Admin/Expense?Page=1&SearchTerm={encoded}&ExpenseCategoryId={category}&DateFrom={from}&DateTo={to}\"", second);
    }
}
