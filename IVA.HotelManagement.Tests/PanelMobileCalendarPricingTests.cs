extern alias WebHost;
using System.Text.RegularExpressions;
using Xunit;
using RoomManagementController = WebHost::IVA.HotelManagement.Web.Controllers.Admin.RoomManagementController;

namespace IVA.HotelManagement.Tests;

// 14.11.2026 — telefon için Fiyat ve Satış Takvimi kısa formu. 26.11.2026: Doluluk Takvimi'nin gün listesi kaldırıldı;
// telefonda varsayılan düzen tablo (kullanıcı kararı). Kaynak denetimleri her ortamda çalışır; davranış testleri Node ile ayrıca:
//     node --test IVA.HotelManagement.Tests/js/admin-calendar-sheet.test.js IVA.HotelManagement.Tests/js/stay-dates.test.js
// Özetin sunucu yolu: RoomCalendarBulkPreviewTests (servis) ve TenantHttpIsolationAcceptanceTests.BulkPricePreview… (HTTP, SQL).
public sealed class PanelMobileCalendarPricingTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));
    private static string CalendarScript => Read("wwwroot", "js", "pages", "admin-calendar.js");
    private static string CalendarView => Read("Views", "Admin", "Calendar", "Index.cshtml");

    [Fact]
    public void CalendarViewHasNoDayList_AndKeepsTableAndCards()
    {
        var view = CalendarView;
        foreach (var gone in new[] { "Gün listesi", "layoutListBtn", "calListBar", "calListDate", "setListDays", "shiftList", "admin-calendar-list.js", "Aylık tablo" })
            Assert.DoesNotContain(gone, view);
        Assert.False(File.Exists(Path.Combine(Web, "wwwroot", "js", "pages", "admin-calendar-list.js")));
        Assert.Contains("id=\"layoutTableBtn\"", view);
        Assert.Contains("id=\"layoutCardsBtn\"", view);
        Assert.Contains("onclick=\"setCalendarLayout('table')\"", view);
        Assert.Contains("onclick=\"setCalendarLayout('cards')\"", view);
        // Hafta ve gün okları (tablo düzeni) yerinde.
        Assert.Contains("onclick=\"shiftTableRange(-1)\"", view);
        Assert.Contains("onclick=\"shiftTableRange(1, 1)\"", view);
    }

    [Fact]
    public void PhoneDefaultsToTheTable_DesktopDefaultIsUnchanged_AndAStoredListIsIgnored()
    {
        var current = Regex.Match(CalendarScript, @"function currentLayout\(\)[\s\S]*?\r?\n    }\r?\n").Value;
        Assert.Contains("if (isPhone()) return phoneLayout || 'table';", current);
        Assert.Contains("return calLayout || ((cfg.roomCount || 0) > 6 ? 'table' : 'cards');", current);
        Assert.Contains("window.matchMedia('(max-width: 767.98px)')", CalendarScript);
        Assert.Contains("var LAYOUTS = ['table', 'cards'];", CalendarScript);
        Assert.Contains("var calLayout = readLayout(LAYOUT_KEY);", CalendarScript);
        Assert.Contains("var phoneLayout = readLayout(PHONE_LAYOUT_KEY);", CalendarScript);
    }

    [Fact]
    public void DayListCodeIsGone_AndDaysCloseThroughTheExistingPath()
    {
        var script = CalendarScript;
        foreach (var gone in new[] { "fetchList", "renderCalendarList", "renderListDay", "syncListBar", "moveList", "setListDays", "shiftList",
                     "setListDate", "listChange", "listBlock", "listUnblock", "LIST_DAYS_KEY", "AdminCalendarList", "cal-mode-list", "cal-layout-list" })
            Assert.DoesNotContain(gone, script);
        Assert.Contains("changeDay('/Admin/Calendar/BlockDate'", script);
        Assert.Contains("changeDay('/Admin/Calendar/UnblockDate'", script);
        Assert.Contains("' satışa kapatıldı.'", script);
        Assert.Contains("' satışa açıldı.'", script);
        Assert.Contains("bootstrap.Modal.getInstance(document.getElementById('dayDetailModal'))?.hide();", script);
    }

    [Fact]
    public void ListCssIsGone_AndTheTableScrollsInsideItsOwnBox()
    {
        var css = Read("wwwroot", "css", "pages", "admin-calendar.css");
        foreach (var gone in new[] { "GÜN LİSTESİ", "cal-list-", ".cal-mode-list", ".cal-layout-list" })
            Assert.DoesNotContain(gone, css);
        Assert.Matches(new Regex(@"\.cal-table-wrap \{\s*overflow: auto;"), css);
    }
    // 23.11.2026: form Fiyatlar sayfasında (Sezonlar → katlı "Satışa kapatma ve en az gece"); fiyat kartı sezon formuna geçti.
    [Fact]
    public void PricingFormIsShortCardsWithAdvancedSectionsAndConfirmation()
    {
        var view = Read("Views", "Admin", "Prices", "_Restrictions.cshtml");
        Assert.DoesNotContain("<table class=\"admin-table\" id=\"bulkRows\"", view);
        Assert.Contains("<fieldset class=\"pricing-card\" data-row>", view);
        var main = view.IndexOf("(BulkCalendarAction.Close, \"Satışa kapat\"), (BulkCalendarAction.Open, \"Satışa aç\"), (BulkCalendarAction.MinStay, \"En az gece\")", StringComparison.Ordinal);
        Assert.True(main > 0, "İlk üç işlem: Satışa kapat, Satışa aç, En az gece.");
        Assert.DoesNotContain("\"Fiyat değiştir\"", view);
        // Diğer kurallar kapalı "Diğer" bölümünde; alanları işleme göre görünür.
        var advanced = Regex.Match(view, @"<details class=""pricing-advanced"" id=""r@\(index\)-advanced"" data-advanced[\s\S]*?</details>").Value;
        foreach (var name in new[] { "BulkCalendarAction.MaxStay", "BulkCalendarAction.ArrivalDeparture", "BulkCalendarAction.StopSell" })
            Assert.Contains(name, view);
        Assert.Contains("advancedActions", advanced);
        foreach (var name in new[] { ".MinNights", ".MaxNights", ".ClosedToArrival", ".ClosedToDeparture", ".StopSell", ".Weekdays" })
            Assert.Contains(name, view);
        // Onay özeti ve yerinde kayıt; ters tarih bitiş alanının altında.
        Assert.Contains("data-preview-url=\"/Admin/RoomManagement/PricingPreview\"", view);
        Assert.Contains("data-partial-submit data-partial-targets=\"#pricingForm,#stayRules,#dayClosures\"", view);
        Assert.Contains("data-end-error>@(reversed ? RoomManagementController.ReversedRangeMessage : \"\")</span>", view);
        var index = Read("Views", "Admin", "Prices", "Index.cshtml");
        var shared = index.IndexOf("<script src=\"~/js/stay-dates.js\" asp-append-version=\"true\"></script>", StringComparison.Ordinal);
        var page = index.IndexOf("<script src=\"~/js/pages/admin-pricing.js\" asp-append-version=\"true\"></script>", StringComparison.Ordinal);
        Assert.True(shared > 0 && page > shared, "stay-dates.js admin-pricing.js'ten önce yüklenmeli.");
        Assert.DoesNotContain("OTA", view);
    }

    [Fact]
    public void PricingScriptPreviewsBeforeSavingAndWritesTheSummaryAsText()
    {
        var script = Read("wwwroot", "js", "pages", "admin-pricing.js");
        Assert.Contains($"var END_MESSAGE = '{RoomManagementController.ReversedRangeMessage}';", script);
        Assert.Contains("window.StayDates.bind(start, end, card.querySelector('[data-end-error]'), null, { sameDay: true, message: END_MESSAGE })", script);
        // Onaysız gönderim durdurulur ve özet istenir; onaydan sonra partial-submit.js kaydeder.
        var submit = Regex.Match(script, @"document\.addEventListener\('submit', function \(event\) \{\s+var target = event\.target;\s+if \(!\(target instanceof HTMLFormElement\) \|\| target\.id !== 'bulkForm'\) return;[\s\S]*?\}\);").Value;
        Assert.Contains("if (confirmed) { confirmed = false; return; }", submit);
        Assert.Contains("event.preventDefault();", submit);
        Assert.Contains("preview(target);", submit);
        // Özet metni yalnız textContent ile yazılır (sunucu metni oda adı taşır).
        var render = Regex.Match(script, @"function renderSummary\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.DoesNotContain("innerHTML", render);
        Assert.Contains("el.textContent = text", script);
        Assert.Contains("document.addEventListener('partial:updated', setup);", script);
    }
}
