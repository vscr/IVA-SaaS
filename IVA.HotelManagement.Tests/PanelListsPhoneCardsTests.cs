using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 (Paket D) — yönetim listeleri 375 px'te yana taşmaz: satır, panel-lists.css'teki kart desenine geçer; hücreler
// data-label ile "etiket + değer" okunur, işlemler kartın altında 44 px düğmelerdir. Masaüstü tablo aynı kalır (kurallar yalnız
// 767 px altında). Kaynak denetimleri her ortamda; HTTP denetimi SQL ile (TenantHttpIsolationAcceptanceTests).
public sealed class PanelListsPhoneCardsTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    public static TheoryData<string, string> Lists => new()
    {
        { "Guests/Index.cshtml", "Konaklama" },
        { "Expenses/Index.cshtml", "Tutar" },
        { "Personnel/Index.cshtml", "E-posta" },
        { "Language/Index.cshtml", "Yerel Ad" },
        { "FeatureCatalog/Index.cshtml", "Kullanım" },
        { "Translation/Index.cshtml", "Bölüm" },
        { "ExtraService/RoomAssign.cshtml", "Fiyat Tipi" },
    };

    [Theory]
    [MemberData(nameof(Lists))]
    public void ListLoadsThePhoneCardsAndLabelsItsCells(string view, string label)
    {
        var text = Read("Views", "Admin", view);
        Assert.Contains("ViewData[\"PanelLists\"] = true;", text);
        Assert.Matches(new Regex("<table class=\"[^\"]*\\bpanel-list-table\\b"), text);
        Assert.Contains("class=\"list-card-title", text.Replace("class=\"fw-semibold list-card-title", "class=\"list-card-title"));
        Assert.Contains($"data-label=\"{label}\"", text);
        Assert.True(Regex.Matches(text, "<td[^>]*data-label=").Count >= 2, view + ": en az iki etiketli hücre olmalı.");
        // İşlemler masaüstünde yerinde kalır: ⋮ menüsü (data-list-actions) bu listelerde kullanılmaz.
        Assert.DoesNotContain("data-list-actions", text);
        // CSP: yeni satır içi betik/olay yok.
        Assert.DoesNotContain("<script>", text);
        Assert.DoesNotMatch(new Regex(@"<td[^>]*\son[a-z]+="), text);
    }

    [Fact]
    public void ActionCellsAreTouchSizedButtonRowsAndTitledIconsSayWhatTheyDo()
    {
        foreach (var view in new[] { "Expenses/Index.cshtml", "Personnel/Index.cshtml", "Language/Index.cshtml",
                     "FeatureCatalog/Index.cshtml", "Translation/Index.cshtml", "ExtraService/RoomAssign.cshtml" })
            Assert.Contains("list-card-actions", Read("Views", "Admin", view));
        Assert.Contains("title=\"Kaldır\"", Read("Views", "Admin", "ExtraService", "RoomAssign.cshtml"));
        var catalog = Read("Views", "Admin", "FeatureCatalog", "Index.cshtml");
        Assert.Contains("class=\"btn btn-sm btn-admin-outline\" title=\"Düzenle\"", catalog);
        Assert.Contains("class=\"btn btn-sm btn-outline-danger\" title=\"Sil\"", catalog);
    }

    [Fact]
    public void LabelledCardRulesLiveOnlyInsideThePhoneQuery()
    {
        var css = Read("wwwroot", "css", "pages", "panel-lists.css");
        var phone = css.IndexOf("@media(max-width:767px)", StringComparison.Ordinal);
        Assert.True(phone > 0, "panel-lists.css telefon sorgusu bulunamadı.");
        foreach (var rule in new[] { "td[data-label]::before { content:attr(data-label);", "> .list-card-actions { display:flex;",
                     ".list-card-actions :is(a, button) { display:inline-flex;", ":is(a, button)[title]::after { content:attr(title); }",
                     "tr:not(:has(> [data-list-actions])) { grid-template-columns:minmax(0,1fr); }" })
        {
            var at = css.IndexOf(rule, StringComparison.Ordinal);
            Assert.True(at > phone, "Kural telefon sorgusunda olmalı: " + rule);
        }
        Assert.Matches(new Regex(@"\.list-card-actions :is\(a, button\) \{[^}]*min-width:44px; min-height:44px;"), css);
    }
}

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelListsPhoneCardsHttpListsRenderLabelledCards()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var hotel = await HotelAsync(host, "lists-cards");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(hotel.Id, "Synthetic extras", [ModuleKeys.ExtraServices]);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var category = new ExpenseCategory { Name = "Fatura", SortOrder = 10, IsActive = true };
            var extra = new ExtraService { Name = "Kahvaltı" };
            db.AddRange(category, extra);
            await db.SaveChangesAsync();
            db.Expenses.Add(new Expense { Date = DateTime.Today, Amount = 1250, Description = "Elektrik", ExpenseCategoryId = category.Id });
            db.RoomExtraServices.Add(new RoomExtraService { RoomId = hotel.Room, ExtraServiceId = extra.Id, Price = 250 });
            await db.SaveChangesAsync();
        }
        using var owner = host.Client(hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, hotel.Email);

        foreach (var (path, labels) in new (string, string[])[]
                 {
                     ("/Admin/Expense", ["Tarih", "Kategori", "Tutar", "Ekleyen"]),
                     ("/Admin/Personnel", ["E-posta", "Rol", "Durum"]),
                     ("/Admin/ExtraService/RoomAssign/" + hotel.Room, ["Fiyat Tipi", "Fiyat (₺)"]),
                     ("/Admin/Guest", []),
                     ("/Admin/FeatureCatalog", []),
                     ("/Admin/Translation", []),
                 })
        {
            var page = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, path));
            Assert.Contains("/css/pages/panel-lists.css", page);
            if (labels.Length == 0) continue;
            Assert.Contains("panel-list-table", page);
            Assert.Contains("class=\"list-card-actions\"", page.Replace("class=\"text-end list-card-actions\"", "class=\"list-card-actions\""));
            foreach (var label in labels) Assert.Contains($"data-label=\"{label}\"", page);
        }
    }
}
