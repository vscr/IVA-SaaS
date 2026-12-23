using System.Text.RegularExpressions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026 — misafir oda sayfası (Room/Details) uygunluk takvimi: iki gün seçilince bitiş gününün solunda çıkan mavi
// şerit flatpickr varsayılan temasının start/endRange box-shadow'uydu. Kaynak denetimi her ortamda çalışır.
public sealed class RoomDetailsCalendarCssTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([Web, .. parts]));

    [Fact]
    public void GuestRangeCalendarHasNoDefaultBlueConnector()
    {
        var css = Read("wwwroot", "css", "pages", "room-details.css");
        var rule = Regex.Match(css,
            @"\.room-book-box \.flatpickr-day\.startRange,\s*\.room-book-box \.flatpickr-day\.endRange,\s*\.room-book-box \.flatpickr-day\.selected\s*\{(?<body>[^}]*)\}");
        Assert.True(rule.Success, "room-details.css: start/endRange kuralı bulunamadı.");
        Assert.Contains("box-shadow: none !important", rule.Groups["body"].Value);
        // Aralık modu yalnız misafir oda takviminde; başka sayfa CSS'i flatpickr aralık gölgesi tanımlamaz.
        var cssRoot = Path.Combine(Web, "wwwroot", "css");
        var others = Directory.EnumerateFiles(cssRoot, "*.css", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith("room-details.css", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains(".startRange", StringComparison.Ordinal)).ToList();
        Assert.Empty(others);
        var rangeScripts = Directory.EnumerateFiles(Path.Combine(Web, "wwwroot", "js", "pages"), "*.js")
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"mode:\s*['""]range['""]")).Select(Path.GetFileName).ToList();
        Assert.Equal(["room-details.js"], rangeScripts);
    }
}
