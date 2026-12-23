extern alias WebHost;
using System.Net;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ConnectedSites = WebHost::IVA.HotelManagement.Web.Services.ChannexConnectedSites;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: "Bağlı siteler" ve son rezervasyon kanal adı; Channex CRS/test kodu (crs-offline) sahibe basılmaz.
public sealed partial class TenantHttpIsolationAcceptanceTests
{
    private static string SitesSection(string html)
    {
        var start = html.IndexOf("id=\"channel-sites\"", StringComparison.Ordinal);
        var end = html.IndexOf("id=\"channel-bookings\"", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        return html[start..end];
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelOwnerSitesHideCrsOfflineAndBookingsShowPlainChannelName()
    {
        using var remote = new SupportRemote();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: ChannelServices(remote));
        var row = await ChannelHotel(host, "channel-sites-crs");
        await using (var seed = host.Services.CreateAsyncScope())
        {
            await seed.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(row.Hotel.Id);
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var connection = (await db.ChannelBookingRevisions.SingleAsync()).ChannelConnectionId;
            foreach (var (code, guest) in new[] { ("crs-offline", "Crs Guest"), ((string?)null, "Empty Guest"), ("SomeRawOta", "Raw Guest") })
                db.ChannelBookingRevisions.Add(new ChannelBookingRevision {
                    ChannelConnectionId = connection, ExternalRevisionId = Guid.NewGuid().ToString(),
                    ExternalBookingId = Guid.NewGuid().ToString(), UniqueBookingId = Guid.NewGuid().ToString(),
                    OtaChannel = code, ReceivedAt = DateTime.UtcNow.AddMinutes(-5),
                    Reservation = new Reservation { RoomId = row.Hotel.Room, GuestName = guest, CheckInDate = Day, CheckOutDate = Day.AddDays(1) } });
            await db.SaveChangesAsync();
        }
        using var owner = host.Client(row.Hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, row.Hotel.Email);
        var html = WebUtility.HtmlDecode(await ChannelPage(owner, "/admin/ChannelManager", remote));
        Assert.DoesNotContain("crs-offline", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SomeRawOta", html);
        var sites = SitesSection(html);
        Assert.Contains("Booking.com", sites);
        foreach (var hidden in new[] { "Kanal yöneticisi", "Channex üzerinden bağlı", "Rezervasyon sitesi" }) Assert.DoesNotContain(hidden, sites);
        foreach (var guest in new[] { "Crs Guest", "Empty Guest", "Raw Guest" }) Assert.Contains(guest, html);
        Assert.Contains("Kanal yöneticisi", html);
        Assert.Contains("Rezervasyon sitesi", html);
    }

    // Sahte Channex: property kimliğine göre bağlı kanal listesi, 500 ya da yanıt vermeme (zaman aşımı).
    private sealed class ChannelListRemote : SupportRemote
    {
        public readonly Dictionary<string, string> Lists = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Failing = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Hanging = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<(HttpMethod Method, string Url)> Requests = [];
        private static string Property(HttpRequestMessage request) =>
            Uri.UnescapeDataString(request.RequestUri!.Query).Split("filter[property_id]=").ElementAtOrDefault(1)?.Split('&')[0] ?? "";
        protected override async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.ToString()));
            var property = Property(request);
            if (Hanging.Contains(property)) await Task.Delay(Timeout.Infinite, ct);
            if (Failing.Contains(property))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{\"errors\":{\"code\":\"boom\"}}") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Lists.GetValueOrDefault(property, "{\"data\":[]}")) };
        }
    }

    private static object Channel(string code, bool active, string property) => new
    {
        type = "channel", id = Guid.NewGuid(), relationships = new { },
        attributes = new { id = "x", title = code + " raw title secret", channel = code, is_active = active,
            properties = new[] { property }, settings = new { hotel_id = "999" } }
    };

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelOwnerSitesListActiveChannexChannelsCachedAndReadOnly()
    {
        using var remote = new ChannelListRemote();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: ChannelServices(remote));
        var row = await ChannelHotel(host, "channel-sites-remote");
        var other = Guid.NewGuid().ToString("D");
        remote.Lists[row.Property] = System.Text.Json.JsonSerializer.Serialize(new
        {
            data = new[] { Channel("AirBNB", true, row.Property), Channel("Expedia", false, row.Property), Channel("Agoda", true, other),
                Channel("SomeNewOta", true, row.Property) },
            meta = new { page = 1, limit = 100, total = 4 }
        });
        using var owner = host.Client(row.Hotel.Host);
        await IsolatedSaasHost.LoginAsync(owner, row.Hotel.Email);
        var html = WebUtility.HtmlDecode(await ChannelPage(owner, "/admin/ChannelManager", remote));
        var sites = SitesSection(html);
        // Channex'teki etkin Airbnb + rezervasyondaki Booking.com; pasif Expedia ve başka property'nin Agoda'sı düşer.
        Assert.Contains("Airbnb", sites); Assert.Contains("Booking.com", sites); Assert.Contains("Diğer site", sites);
        Assert.DoesNotContain("Expedia", sites); Assert.DoesNotContain("Agoda", sites);
        foreach (var raw in new[] { "AirBNB", "SomeNewOta", "raw title secret", "999" }) Assert.DoesNotContain(raw, sites);
        Assert.True(sites.IndexOf("Airbnb", StringComparison.Ordinal) < sites.IndexOf("Booking.com", StringComparison.Ordinal));
        Assert.True(sites.IndexOf("Booking.com", StringComparison.Ordinal) < sites.IndexOf("Diğer site", StringComparison.Ordinal));
        await ChannelPage(owner, "/admin/ChannelManager", remote);
        var request = Assert.Single(remote.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith(ChannexStagingClient.StagingBaseUrl + "channels?", request.Url);
        Assert.Contains("filter[property_id]=" + row.Property, Uri.UnescapeDataString(request.Url));
        Assert.Equal(0, remote.OtherCalls);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task ChannelOwnerSitesFallBackToBookingsOnChannexErrorOrTimeout()
    {
        using var remote = new ChannelListRemote();
        await using var host = await IsolatedSaasHost.StartAsync(restrictedDatabaseRole: true, configureServices: ChannelServices(remote));
        var failing = await ChannelHotel(host, "channel-sites-error");
        var hanging = await ChannelHotel(host, "channel-sites-timeout");
        remote.Failing.Add(failing.Property); remote.Hanging.Add(hanging.Property);
        foreach (var row in new[] { failing, hanging })
        {
            using var owner = host.Client(row.Hotel.Host);
            await IsolatedSaasHost.LoginAsync(owner, row.Hotel.Email);
            var started = DateTime.UtcNow;
            var html = WebUtility.HtmlDecode(await ChannelPage(owner, "/admin/ChannelManager", remote));
            Assert.True(DateTime.UtcNow - started < ConnectedSites.Timeout + TimeSpan.FromSeconds(10));
            var sites = SitesSection(html);
            Assert.Contains("Booking.com", sites);
            foreach (var raw in new[] { "boom", "500", "Channex HTTP", "zaman aşımı" }) Assert.DoesNotContain(raw, sites);
            var before = remote.Requests.Count;
            await ChannelPage(owner, "/admin/ChannelManager", remote); // hata da kısa süre önbellekte: yeniden denenmez
            Assert.Equal(before, remote.Requests.Count);
        }
        Assert.All(remote.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.Contains(remote.Requests, r => r.Url.Contains(failing.Property));
        Assert.Contains(remote.Requests, r => r.Url.Contains(hanging.Property));
        Assert.Equal(0, remote.OtherCalls);
    }
}
