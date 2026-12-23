using System.Text.RegularExpressions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 05.11.2026: Doluluk Takvimi tablo düzeni rezervasyon şeritleriyle çizilir (ivapms.com örnek takvimi).
// Buradaki kaynak denetimleri sayfanın şeritleri güvenli ve erişilebilir çizdiğini sabitler; her ortamda çalışır.
// Şerit hesaplaması wwwroot/js/pages/admin-calendar-bars.js'tedir. Davranış testleri bu xUnit projesinin dışında,
// ayrıca Node ile çalıştırılır (yayın kapısı atlanan testi kabul etmediği için burada Node'a bağlı test yoktur):
//     node --test IVA.HotelManagement.Tests/js/admin-calendar-bars.test.js
public sealed class AdminCalendarBarsTests
{
    private static string Repo => IsolatedSaasHost.FindRepository();
    private static string Web => Path.Combine(Repo, "IVA.HotelManagement.Web");
    private static string Script => File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "pages", "admin-calendar.js"));
    private static string View => File.ReadAllText(Path.Combine(Web, "Views", "Admin", "Calendar", "Index.cshtml"));
    private static string Css => File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "pages", "admin-calendar.css"));

    [Fact]
    public void ViewLoadsTheBarScriptBeforeThePageScript()
    {
        var view = View;
        var bars = view.IndexOf("src=\"~/js/pages/admin-calendar-bars.js\" asp-append-version=\"true\"", StringComparison.Ordinal);
        var page = view.IndexOf("src=\"~/js/pages/admin-calendar.js\" asp-append-version=\"true\"", StringComparison.Ordinal);
        Assert.True(bars > 0 && page > bars, "admin-calendar-bars.js admin-calendar.js'ten önce yüklenmeli.");
    }

    [Fact]
    public void TableLegendNamesEveryBarStateAndCardLegendStays()
    {
        var view = View;
        var table = Regex.Match(view, "<div class=\"cal-status-legend cal-legend-table\"[\\s\\S]*?</div>").Value;
        foreach (var label in new[] { "Onay bekliyor", "Onaylı", "Konaklıyor", "Çıkış yaptı", "Kapalı", "Geçmiş" })
            Assert.Contains(label, table);
        var cards = Regex.Match(view, "<div class=\"cal-status-legend cal-legend-cards\"[\\s\\S]*?</div>").Value;
        Assert.Contains("Müsait", cards);
        Assert.Contains("Dolu", cards);
    }

    [Fact]
    public void BarsAreEscapedFocusableAndOpenTheExistingDayDetail()
    {
        var script = Script;
        var renderBar = Regex.Match(script, @"function renderBar\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.NotEmpty(renderBar);
        Assert.Contains("role=\"button\" tabindex=\"0\"", renderBar);
        Assert.Contains("title=\"${esc(label)}\" aria-label=\"${esc(label)}\"", renderBar);
        Assert.Contains("${esc(bars.barText(segment))}", renderBar);
        Assert.Contains("onkeydown=\"calendarBarKey(event, this)\"", renderBar);
        Assert.DoesNotMatch(@"\$\{(?!esc\(|Number\()[^}]*\}", renderBar);   // her değer esc() ya da Number() ile

        var click = Regex.Match(script, @"function calendarBarClick\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.Contains("event.stopPropagation()", click);
        Assert.Contains("showDayDetail(target)", click);
        var key = Regex.Match(script, @"function calendarBarKey\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.Contains("'Enter'", key);
        Assert.Contains("showDayDetail(", key);
    }

    [Fact]
    public void TableNoLongerPrintsCheckInOutLetters()
    {
        var table = Regex.Match(Script, @"function renderCalendarTable\([\s\S]*?\r?\n    }\r?\n").Value;
        Assert.NotEmpty(table);
        Assert.DoesNotContain("'GÇ'", table);
        Assert.DoesNotContain("? 'G'", table);
        Assert.Contains("onclick=\"showDayDetail(this)\"", table);   // boş gün: hızlı rezervasyon akışı aynen
    }

    [Fact]
    public void BarColoursMatchTheSiteMock()
    {
        var css = Css;
        Assert.Contains(".tone-staying { background: #d9efe4; color: #1a5145; }", css);
        Assert.Contains(".tone-confirmed { background: #e4edf6; color: #244765; }", css);
        Assert.Contains(".tone-closed { background: #f3e9d5; color: #5c491f; }", css);
        Assert.Matches(new Regex(@"\.tone-pending \{[^}]*dashed"), css);
        Assert.Matches(new Regex(@"\.cal-bar \{[^}]*border-radius: 4px;"), css);
    }
}
