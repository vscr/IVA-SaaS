using System.Net;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelCopyHttpRoomCardsKeepCodeOrderAndOwnEncodedTypeWithoutGrouping()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "copy-rooms-a"); var b = await HotelAsync(host, "copy-rooms-b");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var last = new RoomType { Name = "Bungalow <script>type</script>", SortOrder = 99 };
            var first = new RoomType { Name = "Suit", SortOrder = 0 };
            db.RoomTypes.AddRange(last, first); await db.SaveChangesAsync();
            (await db.Rooms.SingleAsync()).RoomTypeId = last.Id;
            db.Rooms.AddRange(new Room { RoomCode = "202", Name = "Second", RoomTypeId = first.Id, Capacity = 2, IsActive = true },
                new Room { RoomCode = "303", Name = "Without type", Capacity = 2, IsActive = true });
            await db.SaveChangesAsync();
        }
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email); await IsolatedSaasHost.LoginAsync(cb, b.Email);
        var raw = await IsolatedSaasHost.PageAsync(ca, "/Admin/RoomManagement");
        var codes = Regex.Matches(raw, "<span class=\"room-mgmt-code\">(.*?)</span>", RegexOptions.Singleline)
            .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value).Trim()).ToArray();
        Assert.Equal(new[] { "Oda 101 · Bungalow <script>type</script>", "Oda 202 · Suit", "Oda 303" }, codes);
        Assert.DoesNotContain("<script>type</script>", raw);
        Assert.DoesNotContain("Bungalow", await IsolatedSaasHost.PageAsync(cb, "/Admin/RoomManagement"));
        await using var verify = host.Services.CreateAsyncScope();
        await verify.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
        Assert.Equal(3, await verify.ServiceProvider.GetRequiredService<ApplicationDbContext>().Rooms.CountAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelCopyHttpChildSummaryFollowsCurrentHotelBandsAfterWarmSettings()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true);
        var a = await HotelAsync(host, "copy-child-a"); var b = await HotelAsync(host, "copy-child-b");
        using var ca = host.Client(a.Host); using var cb = host.Client(b.Host);
        await IsolatedSaasHost.LoginAsync(ca, a.Email); await IsolatedSaasHost.LoginAsync(cb, b.Email);
        async Task<string> Summary(HttpClient client) => WebUtility.HtmlDecode(Regex.Match(
            await IsolatedSaasHost.PageAsync(client, "/Admin/StayRules"),
            "data-child-policy-summary>(.*?)</p>", RegexOptions.Singleline).Groups[1].Value);
        Assert.Contains("7 yaş ve üzeri yetişkin", await Summary(ca));
        foreach (var (bands, adult) in new[] { ("6:free;11:fixed:25.5", 12), ("17:free", 18) })
        {
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Id);
                await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().SetValueAsync(ChildPolicy.BandsKey, bands);
            }
            Assert.Contains($"{adult} yaş ve üzeri yetişkin", await Summary(ca));
            Assert.Contains("7 yaş ve üzeri yetişkin", await Summary(cb));
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PanelCopyHttpPaymentStatesAndRefundAmountRemainReadOnlyAndPermissionBound()
    {
        var provider = new RefundHttpProvider(); await using var host = await RefundHost(provider);
        var a = await RefundHotelAsync(host, "copy-payment");
        var states = new[] { ("Pending", "Ödeme bekleniyor"), ("Failed", "Başarısız"), ("Unexpected", "Durum bilinmiyor"),
            ("RefundUnknown", "İade sonucu bilinmiyor"), ("Refunding", "İade işleniyor"),
            ("ReviewRequired", "İnceleme gerekli"), ("ReviewRefunded", "İnceleme sonrası iade edildi"),
            ("Cancelled", "İptal edildi"), ("Refunded", "İade edildi") };
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(a.Hotel.Id);
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var (state, _) in states) db.Payments.Add(new() { ReservationId = a.First, Amount = 10,
                Provider = "Iyzico", Status = state, ConversationId = "copy-" + state, ProviderTransactionId = "copy-" + state });
            await db.SaveChangesAsync();
        }
        using var owner = host.Client(a.Hotel.Host); await IsolatedSaasHost.LoginAsync(owner, a.Hotel.Email);
        var before = await RefundHttpDigest(host);
        var html = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.First)));
        foreach (var (state, label) in states)
        {
            var item = Assert.Single(Regex.Matches(html, "<li class=\"pay-item[^\"]*\">.*?</li>", RegexOptions.Singleline)
                .Select(m => m.Value).Where(s => s.Contains(">copy-" + state + "</span>")));
            Assert.Contains(">" + label + "</span>", item);
            Assert.DoesNotContain("data-refund-label", item);
        }
        var main = RefundHtmlForm(html, a.Payment);
        Assert.Contains("data-refund-label>100,00 TRY iade et</span>", main);
        Assert.Contains("data-group-max=\"300.00\"", main);
        Assert.Contains("data-refund-label>200,00 TRY iade et</span>",
            RefundHtmlForm(WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.Second))), a.Payment));
        await MembershipAndLoginAsync(host, a.Hotel, owner, TenantRole.Staff);
        Assert.DoesNotContain("data-refund-label", await IsolatedSaasHost.PageAsync(owner, RefundDetail(a.First)));
        Assert.Equal(0, provider.Calls); Assert.Equal(0, provider.Cancels);
        Assert.Equal(before, await RefundHttpDigest(host));
    }
}
