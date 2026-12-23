using System.Text.RegularExpressions;
using Xunit;

namespace IVA.HotelManagement.Tests;

// Otomatik yakınlaştırma CSS ile kapanır; elle yakınlaştırma viewport ile kısıtlanmaz.
public sealed class MobileNoZoomContractTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");

    [Fact]
    public void EveryPageHeadLoadsTheRulesAndKeepsManualZoom()
    {
        var pages = Directory.EnumerateFiles(Path.Combine(Web, "Views"), "*.cshtml", SearchOption.AllDirectories)
            .Select(path => (Path: path, Text: File.ReadAllText(path)))
            .Where(page => page.Text.Contains("name=\"viewport\"", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(pages);
        Assert.All(pages, page =>
        {
            Assert.Contains("href=\"~/css/mobile-no-zoom.css\" asp-append-version=\"true\"", page.Text);
            Assert.DoesNotMatch("maximum-scale|minimum-scale|user-scalable", page.Text);
        });
    }

    [Fact]
    public void RulesCoverFormFocusAndDoubleTapWithoutBlockingPinch()
    {
        var css = File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "mobile-no-zoom.css"));

        Assert.Matches(new Regex(@"touch-action:\s*manipulation"), css);
        Assert.DoesNotMatch(@"touch-action:\s*(none|pan-[xy]\s*;)", css);
        Assert.Matches(new Regex(@"@media \(pointer: coarse\)[\s\S]*select,[\s\S]*textarea,[\s\S]*font-size: 16px !important"), css);
    }
}
