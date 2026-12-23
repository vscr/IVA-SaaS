using System.Net;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: Kanal Yönetimi sahip sayfası tasarımı (telefon önce). Bölüm kimlikleri (keep-place) ve formlar korunur;
// yapılacaklar doluysa durum kartının hemen altında, boşsa olumlu tek cümleyle rezervasyonlardan sonra gelir.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static int At(string html, string marker)
    {
        var index = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(index >= 0, marker);
        return index;
    }

    // Yalnız sahip sayfasının gövdesi (yerleşimin betikleri hariç): data-channel-owner → destek bölümünün sonu.
    private static string OwnerBody(string html)
    {
        var start = At(html, "data-channel-owner");
        var end = html.IndexOf("</section>", At(html, "id=\"channel-support\""), StringComparison.Ordinal);
        Assert.True(end > start);
        return html[start..end];
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelOwnerPageShowsStatusChipsBadgesAndTasksInPhoneFirstOrder()
    {
        using var remote = new SupportRemote();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: ChannelServices(remote));
        var row = await ChannelHotel(host, "channel-owner-layout");
        using var owner = host.Client(row.Hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, row.Hotel.Email);
        const string root = "/admin/ChannelManager";

        // Açık uyarı (booking_modification) var: dikkat tonu, yapılacaklar durumun hemen altında, rozet "Değişti".
        var html = WebUtility.HtmlDecode(await ChannelPage(owner, root, remote));
        var page = OwnerBody(html);
        Assert.True(At(page, "id=\"channel-status\"") < At(page, "id=\"channel-actions\""));
        Assert.True(At(page, "id=\"channel-actions\"") < At(page, "id=\"channel-sites\""));
        Assert.True(At(page, "id=\"channel-sites\"") < At(page, "id=\"channel-bookings\""));
        Assert.True(At(page, "id=\"channel-bookings\"") < At(page, "id=\"channel-support\""));
        Assert.Contains("channel-status-icon", page);
        Assert.Contains("channel-tasks has-tasks", page);
        Assert.Contains("<span class=\"channel-site-mark\" aria-hidden=\"true\">B</span>Booking.com</li>", page);
        Assert.Contains("<span class=\"channel-chip\">Booking.com</span>", page);
        Assert.Contains("<span class=\"channel-badge warning\">Değişti</span>", page);
        Assert.Contains("action=\"/admin/ChannelManager/ResolveIssue\"", page);
        Assert.Contains("Destek için IVA yöneticinizle iletişime geçin.", page); // destek adresi yok: form yerine sade cümle
        foreach (var forbidden in new[] { "style=", "<script", " onclick=", " onchange=" }) Assert.DoesNotContain(forbidden, page);

        // Uyarı çözülünce: olumlu cümle, yapılacaklar rezervasyonlardan sonra.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(row.Hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.ChannelSyncIssues.SingleAsync()).IsResolved = true;
            await db.SaveChangesAsync();
        }
        html = WebUtility.HtmlDecode(await ChannelPage(owner, root, remote));
        page = OwnerBody(html);
        Assert.True(At(page, "id=\"channel-bookings\"") < At(page, "id=\"channel-actions\""));
        Assert.True(At(page, "id=\"channel-actions\"") < At(page, "id=\"channel-support\""));
        Assert.Contains("Yapmanız gereken bir şey yok.", page);
        Assert.DoesNotContain("has-tasks", page);
    }
}
