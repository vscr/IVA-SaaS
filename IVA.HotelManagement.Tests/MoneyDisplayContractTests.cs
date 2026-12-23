using System.Globalization;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class MoneyDisplayContractTests
{
    [Theory]
    [InlineData("1400", "1.400")]
    [InlineData("1399.50", "1.399,50")]
    [InlineData("700.25", "700,25")]
    [InlineData("0", "0")]
    [InlineData("-1399.50", "-1.399,50")]
    [InlineData("-1400", "-1.400")]
    [InlineData("1234567890123.45", "1.234.567.890.123,45")]
    public void DisplayKeepsCentsAndUsesTurkishSeparatorsRegardlessOfProcessCulture(string input, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (var language in new[] { "tr-TR", "en-US", "ar-SA" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(language);
                Assert.Equal(expected, MoneyFormat.Display(decimal.Parse(input, CultureInfo.InvariantCulture)));
            }
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Fact]
    public void PricesStickyAndOverflowFixStayInsideWidePageSpecificRules()
    {
        var css = File.ReadAllText(Path.Combine(IsolatedSaasHost.FindRepository(),
            "IVA.HotelManagement.Web", "wwwroot", "css", "pages", "admin-prices.css"));
        var wide = Regex.Match(css, @"@media \(min-width: 1200px\) \{([\s\S]*?)\r?\n\}");
        Assert.True(wide.Success);
        Assert.Contains("body:has(.prices-page)", wide.Value);
        Assert.Contains("body:has(.prices-page) .admin-main { overflow-x: clip; }", wide.Value);
        Assert.Matches(@"\.prices-page \.prices-aside\s*\{\s*position: sticky;", wide.Value);
        Assert.Contains("top: calc(var(--admin-topbar-height)", wide.Value);
        Assert.Contains("max-height: calc(100dvh", wide.Value);
        Assert.Contains("overflow-y: auto;", wide.Value);
        Assert.DoesNotContain("position: sticky", css.Replace(wide.Value, ""));
        Assert.DoesNotContain("overflow-x: clip", css.Replace(wide.Value, ""));
    }
}
