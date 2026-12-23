using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static readonly DateOnly LicenseDay = new(2026, 10, 26);

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SubscriptionPlatformFormExpiresPanelWritesKeepsReadsAndRenewalRestoresWrites()
    {
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
            services.AddScoped<TenantSubscriptionService>(sp => new(sp.GetRequiredService<ApplicationDbContext>(),
                new SubscriptionServiceTests.Frozen(new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero)))));
        var a = await HotelAsync(host, "license-a"); var b = await HotelAsync(host, "license-b");
        await using (var scope = host.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<TenantCatalogService>().SetModulesAsync(a.Id, "Synthetic", [ModuleKeys.IcalSync]);
        var path = $"/Platform/{a.Id}/Subscription";
        using var anonymousPlatform = host.Client(IsolatedSaasHost.PlatformHost);
        Assert.Equal(HttpStatusCode.Redirect, (await anonymousPlatform.GetAsync(path)).StatusCode);
        using var platform = host.Client(IsolatedSaasHost.PlatformHost);
        await IsolatedSaasHost.LoginAsync(platform, IsolatedSaasHost.PlatformEmail);
        Assert.Contains("Lisans tanımlanmamış", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, path)));
        Assert.Contains("Lisans tanımlanmamış", WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, $"/Platform/{a.Id}")));
        using var owner = host.Client(a.Host); await IsolatedSaasHost.LoginAsync(owner, a.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(path)).StatusCode);
        var edit = $"/Admin/RoomManagement/Edit/{a.Room}";
        var roomPage = await IsolatedSaasHost.PageAsync(owner, edit);
        var token = IsolatedSaasHost.Input(roomPage, "__RequestVerificationToken");
        Assert.Contains("Lisans tanımlanmamış", WebUtility.HtmlDecode(roomPage));
        var form = LicenseForm(0, LicenseDay.AddDays(-16));
        using (var noCsrf = await platform.PostAsync(path, new FormUrlEncodedContent(form))) Assert.Equal(HttpStatusCode.BadRequest, noCsrf.StatusCode);
        var invalid = LicenseForm(0, LicenseDay.AddDays(-16)); invalid["Fee"] = "1,23";
        using (var response = await IsolatedSaasHost.PostAsync(platform, path, path, invalid))
        { Assert.Equal(HttpStatusCode.OK, response.StatusCode); Assert.Contains("Geçerli dönem ücreti", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync())); }
        using (var response = await IsolatedSaasHost.PostAsync(platform, path, path, form)) Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        // 15.11.2026 düzenleyici: aynı POST alanları, gizli sürüm, durum kartları, sunucu sabitleri ve otel saatinde geçmiş.
        var editor = await IsolatedSaasHost.PageAsync(platform, path);
        Assert.Equal("1", IsolatedSaasHost.Input(editor, "ExpectedRevision"));
        Assert.Matches("<input type=\"hidden\" name=\"ExpectedRevision\" value=\"1\"", editor);
        Assert.Equal(LicenseDay.AddDays(-30).ToString("yyyy-MM-dd"), IsolatedSaasHost.Input(editor, "PeriodStart"));
        Assert.Equal(LicenseDay.AddDays(-16).ToString("yyyy-MM-dd"), IsolatedSaasHost.Input(editor, "PeriodEnd"));
        Assert.Equal("1999.95", IsolatedSaasHost.Input(editor, "Fee"));
        Assert.Contains("name=\"Reason\"", editor);
        foreach (var state in new[] { "Active", "Suspended", "Cancelled" })
            Assert.Matches($"<input type=\"radio\" name=\"State\" value=\"{state}\"", editor);
        Assert.Matches("<input type=\"radio\" name=\"State\" value=\"Active\" checked=\"checked\"", editor);
        Assert.DoesNotContain("<select id=\"State\"", editor);
        Assert.Contains($"data-warning-days=\"{SubscriptionPolicy.WarningDays}\"", editor);
        Assert.Contains($"data-grace-days=\"{SubscriptionPolicy.GraceDays}\"", editor);
        Assert.Matches(@"data-today=""\d{4}-\d{2}-\d{2}""", editor);
        Assert.Contains("data-current-fee=\"1999.95\"", editor);
        Assert.Contains("data-extend-months=\"12\"", editor);
        Assert.Contains("/js/license-dates.js", editor); Assert.Contains("/js/pages/platform-subscription.js", editor);
        Assert.Contains("id=\"license-overview\"", editor);
        Assert.Contains("lic-bar", editor);
        var decoded = WebUtility.HtmlDecode(editor);
        Assert.Contains("İlk lisans", decoded);
        // Europe/Istanbul (UTC+3): 12:00 UTC kaydı 15:00 görünür, UTC başlıkta.
        Assert.Contains("title=\"UTC 2026-10-26 12:00:00\"", editor);
        Assert.Contains(">26.10.2026 15:00</time>", editor);
        Assert.Contains("Europe/Istanbul saat dilimiyle", decoded);
        using (var stale = await IsolatedSaasHost.PostAsync(platform, path, path, LicenseForm(0, LicenseDay.AddDays(40))))
        { Assert.Equal(HttpStatusCode.OK, stale.StatusCode); Assert.Contains("başka bir işlemde değişmiş", WebUtility.HtmlDecode(await stale.Content.ReadAsStringAsync())); }
        var restricted = await IsolatedSaasHost.PageAsync(owner, edit);
        Assert.Contains("data-readonly=\"true\"", restricted);
        Assert.Contains("admin-subscription.js", restricted);
        async Task<HttpResponseMessage> PanelPost(string action, Dictionary<string, string> values, bool html = false)
        {
            values["__RequestVerificationToken"] = token;
            using var request = new HttpRequestMessage(HttpMethod.Post, action) { Content = new FormUrlEncodedContent(values) };
            if (html) request.Headers.Accept.ParseAdd("text/html");
            return await owner.SendAsync(request);
        }
        var rename = $"/Admin/RoomManagement/RenameCode/{a.Room}";
        using (var denied = await PanelPost(rename, new() { ["expectedCode"] = "101", ["newCode"] = "202" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var json = JsonDocument.Parse(await denied.Content.ReadAsStringAsync());
            Assert.Equal("subscription_read_only", json.RootElement.GetProperty("code").GetString()); Assert.True(denied.Headers.CacheControl!.NoStore);
        }
        using (var denied = await PanelPost(rename, new() { ["expectedCode"] = "101", ["newCode"] = "202" }, html: true))
        { Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode); Assert.Contains("Bu işlem şu anda kaydedilemiyor", WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync())); }
        using (var denied = await PanelPost("/UpdateIcalUrls", new())) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        foreach (var url in new[] { "/Admin/Report?year=2026", "/Admin/Cash/Excel", "/Admin/ReservationManagement/Export", "/Room/Calendar/101.ics", "/" })
        {
            using var readable = await owner.GetAsync(url); Assert.Equal(HttpStatusCode.OK, readable.StatusCode); Assert.True(readable.Headers.CacheControl!.NoStore);
        }
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Staff);
        using (var denied = await PanelPost("/Admin/Calendar/UpdateDailyStatus", new() { ["id"] = "0", ["newStatus"] = "3" })) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await MembershipAndLoginAsync(host, a, owner, TenantRole.Owner);
        using var other = host.Client(b.Host); await IsolatedSaasHost.LoginAsync(other, b.Email);
        using (var allowed = await IsolatedSaasHost.PostAsync(other, $"/Admin/RoomManagement/Edit/{b.Room}", $"/Admin/RoomManagement/RenameCode/{b.Room}", new() { ["expectedCode"] = "101", ["newCode"] = "202" }))
            Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        Assert.Contains("name=\"expectedCode\" value=\"101\"", await IsolatedSaasHost.PageAsync(owner, edit));
        using (var renewed = await IsolatedSaasHost.PostAsync(platform, path, path, LicenseForm(1, LicenseDay.AddDays(40)))) Assert.Equal(HttpStatusCode.Redirect, renewed.StatusCode);
        // Yenilemede geçmiş yalnız değişen alanı (dönem) gösterir; ücret ve durum satırı yalnız ilk lisansta.
        var history = WebUtility.HtmlDecode(await IsolatedSaasHost.PageAsync(platform, path));
        Assert.Equal(2, Regex.Matches(history, "class=\"k\">Dönem<").Count);
        Assert.Single(Regex.Matches(history, "class=\"k\">Ücret<"));
        Assert.Single(Regex.Matches(history, "class=\"k\">Durum<"));
        Assert.Contains(LicenseDay.AddDays(-16).ToString("dd.MM.yyyy"), history);
        Assert.Contains("data-revision=\"2\"", history);
        using (var allowed = await PanelPost(rename, new() { ["expectedCode"] = "101", ["newCode"] = "303" })) Assert.Equal(HttpStatusCode.Redirect, allowed.StatusCode);
        Assert.Equal("303", IsolatedSaasHost.Input(await IsolatedSaasHost.PageAsync(owner, edit), "expectedCode"));
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(1999.95m, (await db.TenantSubscriptions.SingleAsync(s => s.HotelId == a.Id)).Fee);
            Assert.Equal(2, await db.TenantSubscriptionChanges.CountAsync(s => s.HotelId == a.Id));
            Assert.False(await db.TenantSubscriptions.AnyAsync(s => s.HotelId == b.Id));
            Assert.All(await db.Tenants.ToListAsync(), t => Assert.True(t.IsActive));
        }
        using (var logout = await IsolatedSaasHost.PostAsync(owner, edit, "/Admin/Logout", new())) Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData(SubscriptionState.Suspended)]
    [InlineData(SubscriptionState.Cancelled)]
    public async Task SubscriptionManualReadOnlyKeepsSignedPaymentWebhookAndScopedJobsOpen(SubscriptionState state)
    {
        var probe = new PaymentProbe();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: services =>
        {
            services.RemoveAll<IPaymentServiceFactory>();
            services.AddScoped<IPaymentServiceFactory>(sp => new SyntheticProvider(sp.GetRequiredService<ITenantContext>(), probe));
        });
        var hotel = await HotelAsync(host, "license-callback");
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var sp = scope.ServiceProvider; var db = sp.GetRequiredService<ApplicationDbContext>();
            var actor = (await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByEmailAsync(IsolatedSaasHost.PlatformEmail))!;
            await sp.GetRequiredService<TenantSubscriptionService>().UpdateAsync(hotel.Id,
                new(LicenseDay.AddDays(-30), LicenseDay.AddDays(30), 100, state, 0, "Synthetic manual state"), actor.Id);
            await sp.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)); probe.Bindings[hotel.Id] = token;
            db.Payments.Add(new Payment { Reservation = new Reservation { RoomId = hotel.Room, GuestName = "Synthetic payer", GuestCount = 1,
                TotalPrice = 100, CheckInDate = Day, CheckOutDate = Day.AddDays(1) }, Provider = "Iyzico", ConversationId = "same-basket",
                Amount = 100, CheckoutTokenHash = PaymentVerification.HashToken(token) });
            await db.SaveChangesAsync();
        }
        using var client = host.Client(hotel.Host);
        using (var bad = await client.PostAsync("/Reservation/PaymentCallback?cid=same-basket", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = "wrong" }))) Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        for (var i = 0; i < 2; i++)
        {
            using var callback = await client.PostAsync("/Reservation/PaymentCallback?cid=same-basket", new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = probe.Bindings[hotel.Id] }));
            Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        }
        var property = Guid.NewGuid().ToString(); var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await WebhookAsync(host, hotel, property, secret, true, true);
        using (var invalid = await client.PostAsJsonAsync("/api/channex/webhook", new { @event = "booking_new", property_id = property })) Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/channex/webhook") { Content = JsonContent.Create(new { @event = "booking_new", property_id = property }) })
        {
            request.Headers.Add("X-Channex-Webhook-Secret", secret);
            using var accepted = await client.SendAsync(request); Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }
        Assert.Equal(1, host.Services.GetRequiredService<ChannexWebhookQueue>().PendingCount);
        var executed = new List<Guid>();
        await host.Services.GetRequiredService<TenantJobDispatcher>().RunAsync("synthetic-license-check", async (sp, ct) =>
        {
            executed.Add(sp.GetRequiredService<ITenantContext>().Tenant.Id);
            await sp.GetRequiredService<ISiteSettingService>().SetValueAsync("d74_job_marker", "completed");
        }, CancellationToken.None);
        Assert.Equal(new[] { hotel.Id }, executed);
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializeJobAsync(hotel.Id);
            var sp = scope.ServiceProvider; var db = sp.GetRequiredService<ApplicationDbContext>();
            Assert.True((await sp.GetRequiredService<TenantSubscriptionService>().GetStatusAsync(hotel.Id)).IsReadOnly);
            Assert.Equal(100, (await db.Reservations.SingleAsync()).PaidAmount);
            Assert.Equal(1, await db.PaymentEntries.CountAsync());
            Assert.Equal("completed", (await db.SiteSettings.SingleAsync(s => s.Key == "d74_job_marker")).Value);
        }
        await IsolatedSaasHost.LoginAsync(client, hotel.Email);
        var edit = await IsolatedSaasHost.PageAsync(client, $"/Admin/RoomManagement/Edit/{hotel.Room}");
        Assert.Contains("data-readonly=\"true\"", edit);
        // Security operations remain usable while commercial panel writes are paused.
        using var logout = await IsolatedSaasHost.PostAsync(client, $"/Admin/RoomManagement/Edit/{hotel.Room}", "/Admin/Logout", new());
        Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
    }

    private static Dictionary<string, string> LicenseForm(long revision, DateOnly end) => new()
    {
        ["PeriodStart"] = LicenseDay.AddDays(-30).ToString("yyyy-MM-dd"), ["PeriodEnd"] = end.ToString("yyyy-MM-dd"),
        ["Fee"] = "1999.95", ["State"] = "Active", ["ExpectedRevision"] = revision.ToString(), ["Reason"] = "Synthetic license renewal"
    };
}
