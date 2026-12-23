using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class SubscriptionPolicyTests
{
    [Theory]
    [InlineData(-15, SubscriptionAccess.Active, false)]
    [InlineData(-14, SubscriptionAccess.Active, false)]
    [InlineData(-13, SubscriptionAccess.Expiring, false)]
    [InlineData(-1, SubscriptionAccess.Expiring, false)]
    [InlineData(0, SubscriptionAccess.Expiring, false)]
    [InlineData(1, SubscriptionAccess.Grace, false)]
    [InlineData(13, SubscriptionAccess.Grace, false)]
    [InlineData(14, SubscriptionAccess.Grace, false)]
    [InlineData(15, SubscriptionAccess.Expired, true)]
    [InlineData(400, SubscriptionAccess.Expired, true)]
    public void EndDateInclusiveAndExactlyFourteenWarningAndGraceDays(int days, SubscriptionAccess access, bool readOnly)
    {
        var end = new DateOnly(2026, 10, 26);
        var result = SubscriptionPolicy.Evaluate(new() { PeriodStart = end.AddDays(-100), PeriodEnd = end }, end.AddDays(days));
        Assert.Equal(access, result.Access); Assert.Equal(readOnly, result.IsReadOnly);
    }

    [Theory]
    [InlineData(SubscriptionState.Suspended, SubscriptionAccess.Suspended)]
    [InlineData(SubscriptionState.Cancelled, SubscriptionAccess.Cancelled)]
    public void ManualStateImmediatelyOverridesFutureAndCurrentPeriods(SubscriptionState state, SubscriptionAccess access)
    {
        foreach (var offset in new[] { -40, 0, 100 })
        {
            var result = SubscriptionPolicy.Evaluate(new() { State = state, PeriodStart = new(2026, 10, 26), PeriodEnd = new(2027, 10, 26) }, new DateOnly(2026, 10, 26).AddDays(offset));
            Assert.Equal(access, result.Access); Assert.True(result.IsReadOnly);
        }
    }

    [Fact]
    public void MissingLicenseWarnsWithoutClosingPanelAndFuturePeriodIsReadOnly()
    {
        var today = new DateOnly(2026, 10, 26);
        var missing = SubscriptionPolicy.Evaluate(null, today);
        Assert.Equal(SubscriptionAccess.Unconfigured, missing.Access); Assert.False(missing.IsReadOnly); Assert.True(missing.ShowBanner);
        Assert.True(SubscriptionPolicy.Evaluate(new() { PeriodStart = today.AddDays(1), PeriodEnd = today.AddDays(100) }, today).IsReadOnly);
        Assert.False(SubscriptionPolicy.Evaluate(new() { PeriodStart = today, PeriodEnd = today.AddDays(100) }, today).IsReadOnly);
    }

    [Fact]
    public void MinMaxAndLeapDatesDoNotOverflowOrLoseAnInclusiveDay()
    {
        Assert.False(SubscriptionPolicy.Evaluate(new() { PeriodStart = DateOnly.MinValue, PeriodEnd = DateOnly.MaxValue }, DateOnly.MaxValue).IsReadOnly);
        Assert.True(SubscriptionPolicy.Evaluate(new() { PeriodStart = DateOnly.MinValue, PeriodEnd = DateOnly.MinValue }, DateOnly.MaxValue).IsReadOnly);
        var leap = new TenantSubscription { PeriodStart = new(2024, 1, 1), PeriodEnd = new(2024, 2, 29) };
        Assert.Equal(SubscriptionAccess.Grace, SubscriptionPolicy.Evaluate(leap, new(2024, 3, 14)).Access);
        Assert.Equal(SubscriptionAccess.Expired, SubscriptionPolicy.Evaluate(leap, new(2024, 3, 15)).Access);
    }

    // Platform lisans ekranı uyarı/tolerans günlerini sunucu sabitlerinden (data-warning-days/data-grace-days) alır ve
    // wwwroot/js/license-dates.js ile hesaplar. Ortak örnek tablosu (Tests/js/license-period-samples.json) hem bu testte
    // Evaluate'e karşı hem license-dates.test.js'te JS'e karşı doğrulanır; sabitler değişirse ikisi birlikte kırılır.
    [Fact]
    public void SharedLicenseSamplesMatchEvaluateAndJsConstants()
    {
        var path = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Tests", "js", "license-period-samples.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        Assert.Equal(SubscriptionPolicy.WarningDays, root.GetProperty("warningDays").GetInt32());
        Assert.Equal(SubscriptionPolicy.GraceDays, root.GetProperty("graceDays").GetInt32());
        static DateOnly Day(System.Text.Json.JsonElement e, string name) => DateOnly.ParseExact(e.GetProperty(name).GetString()!, "yyyy-MM-dd");
        var count = 0;
        foreach (var sample in root.GetProperty("policy").EnumerateArray())
        {
            var end = Day(sample, "end");
            var license = new TenantSubscription { PeriodStart = end.AddDays(-400), PeriodEnd = end };
            var warning = Day(sample, "warningStart"); var grace = Day(sample, "graceEnd"); var readOnly = Day(sample, "readOnlyFrom");
            Assert.Equal(warning, SubscriptionPolicy.WarningStart(end)); Assert.Equal(grace, SubscriptionPolicy.GraceEnd(end));
            Assert.Equal(readOnly, SubscriptionPolicy.ReadOnlyFrom(end));
            Assert.Equal(SubscriptionAccess.Active, SubscriptionPolicy.Evaluate(license, warning.AddDays(-1)).Access);
            Assert.Equal(SubscriptionAccess.Expiring, SubscriptionPolicy.Evaluate(license, warning).Access);
            Assert.Equal(SubscriptionAccess.Expiring, SubscriptionPolicy.Evaluate(license, end).Access);
            Assert.Equal(SubscriptionAccess.Grace, SubscriptionPolicy.Evaluate(license, end.AddDays(1)).Access);
            Assert.Equal(SubscriptionAccess.Grace, SubscriptionPolicy.Evaluate(license, grace).Access);
            Assert.False(SubscriptionPolicy.Evaluate(license, grace).IsReadOnly);
            Assert.Equal(SubscriptionAccess.Expired, SubscriptionPolicy.Evaluate(license, readOnly).Access);
            Assert.True(SubscriptionPolicy.Evaluate(license, readOnly).IsReadOnly);
            count++;
        }
        Assert.True(count >= 5, $"örnek sayısı {count}");
        // Dahil dönem sonu örnekleri: gün sayısı başlangıç ve son gün dahil.
        foreach (var sample in root.GetProperty("periodEnd").EnumerateArray())
            Assert.Equal(sample.GetProperty("days").GetInt32(), Day(sample, "end").DayNumber - Day(sample, "start").DayNumber + 1);
    }

    [Fact]
    public void PolicyDateHelpersStayInsideCalendarAtExtremes()
    {
        Assert.Equal(DateOnly.MaxValue, SubscriptionPolicy.GraceEnd(DateOnly.MaxValue));
        Assert.Equal(DateOnly.MaxValue, SubscriptionPolicy.ReadOnlyFrom(DateOnly.MaxValue.AddDays(-3)));
        Assert.Equal(DateOnly.MinValue, SubscriptionPolicy.WarningStart(DateOnly.MinValue.AddDays(2)));
    }

    [Fact]
    public void LicensePageRendersPolicyConstantsFromServerAndScriptsDoNotHardcodeThem()
    {
        var web = Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");
        var view = File.ReadAllText(Path.Combine(web, "Views", "Platform", "Subscription.cshtml"));
        Assert.Contains("data-warning-days=\"@SubscriptionPolicy.WarningDays\"", view);
        Assert.Contains("data-grace-days=\"@SubscriptionPolicy.GraceDays\"", view);
        foreach (var script in new[] { Path.Combine("js", "license-dates.js"), Path.Combine("js", "pages", "platform-subscription.js") })
        {
            var code = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(Path.Combine(web, "wwwroot", script)), @"//.*$", "", System.Text.RegularExpressions.RegexOptions.Multiline);
            Assert.DoesNotMatch($@"\b({SubscriptionPolicy.WarningDays}|{SubscriptionPolicy.GraceDays})\b", code);
        }
        var page = File.ReadAllText(Path.Combine(web, "wwwroot", "js", "pages", "platform-subscription.js"));
        Assert.Contains("form.dataset.warningDays", page); Assert.Contains("form.dataset.graceDays", page);
    }
}
