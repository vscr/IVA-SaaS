using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class RefundAllocationTests
{
    [Fact]
    public void CentsAreExactNonNegativeAndBoundedEvenWhenLastRoomsHaveNoShare()
    {
        for (var cents = 1; cents <= 600; cents++)
        {
            var budgets = new Dictionary<int, decimal> { [1] = 1, [2] = 2, [3] = 3, [4] = 0 };
            var split = RefundAllocation.Split(cents / 100m, budgets);
            Assert.Equal(cents / 100m, split.Values.Sum());
            Assert.All(split, row => Assert.InRange(row.Value, 0, budgets[row.Key]));
            Assert.False(split.ContainsKey(4));
        }
        var tied = RefundAllocation.Split(.02m, new Dictionary<int, decimal> { [3] = 1, [1] = 1, [2] = 1 });
        Assert.Equal(new decimal[] { .01m, .01m, 0 }, tied.OrderBy(x => x.Key).Select(x => x.Value));
    }
    [Fact]
    public void OvershareIsRejectedAndLargeBalancesDoNotOverflow()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundAllocation.Split(1.01m, new Dictionary<int, decimal> { [1] = 1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RefundAllocation.Split(.001m, new Dictionary<int, decimal> { [1] = 1 }));
        var split = RefundAllocation.Split(100000000000000m, new Dictionary<int, decimal> { [1] = 100000000000000m, [2] = 100000000000000m });
        Assert.Equal(100000000000000m, split.Values.Sum());
        Assert.Equal(3.33m, RefundAllocation.InPaymentCurrency(100, 30));
        Assert.Equal(0, RefundAllocation.InPaymentCurrency(.01m, 40));
    }
    [Theory]
    [InlineData("12.50", true, 12.5)]
    [InlineData("12,50", true, 12.5)]
    [InlineData("1.250,50", true, 1250.5)]
    [InlineData("1.250", true, 1250)]
    [InlineData("2500", true, 2500)]
    [InlineData(" ₺1.250,50 TRY ", true, 1250.5)]
    [InlineData("0", true, 0)]
    [InlineData("-1", false, 0)]
    [InlineData("1e3", false, 0)]
    [InlineData("1,234", false, 0)]
    [InlineData("1.25,00", false, 0)]
    [InlineData("12,3456", false, 0)]
    [InlineData("1,2,3", false, 0)]
    [InlineData("", false, 0)]
    public void PanelMoneyDoesNotTurnDotDecimalsIntoHundreds(string text, bool valid, decimal expected)
    {
        Assert.Equal(valid, MoneyInput.TryParse(text, out var actual)); Assert.Equal(expected, actual);
    }
}
