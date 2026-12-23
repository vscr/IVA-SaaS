using Xunit;

namespace IVA.HotelManagement.Tests;

// Takvim/Raporlar sekmesi iframe'de tam panel düzeniyle açılır; lisans uyarısı üst sayfada bir kez görünür.
public sealed class SubscriptionNoticeEmbedContractTests
{
    private static string Web => Path.Combine(IsolatedSaasHost.FindRepository(), "IVA.HotelManagement.Web");

    [Fact]
    public void EmbeddedPagesHideTheNoticeButKeepItForReadOnlyScript()
    {
        var css = File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "admin.css"));
        var notice = File.ReadAllText(Path.Combine(Web, "Views", "Shared", "_SubscriptionNotice.cshtml"));
        var script = File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "admin-subscription.js"));

        Assert.Matches(@"html\.admin-embed #subscription-notice \{[^}]*display: none !important", css);
        Assert.DoesNotMatch(@"(?m)^\s*#subscription-notice[^{]*\{[^}]*display: none", css);
        Assert.Contains("id=\"subscription-notice\"", notice);
        Assert.Contains("getElementById('subscription-notice')", script);
    }
}
