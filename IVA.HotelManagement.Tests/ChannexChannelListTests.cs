using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 22.11.2026: Kanal Yönetimi "Bağlı siteler" için Channex kanal listesi okuması (yalnız GET, sayfalı, property süzgeçli).
public sealed class ChannexChannelListTests
{
    private sealed class Pages(Func<int, string> page) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            var number = int.Parse(query.Split("pagination[page]=")[1].Split('&')[0]);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page(number)) });
        }
    }

    [Fact]
    public async Task ReadsEveryPageKeepsOnlyThisPropertyAndSendsOnlyGet()
    {
        var property = Guid.NewGuid().ToString("D");
        var other = Guid.NewGuid().ToString("D");
        object Item(string code, bool active, string owner, bool viaRelationships = false) => viaRelationships
            ? new { id = Guid.NewGuid(), type = "channel", attributes = new { channel = code, is_active = active },
                relationships = new { properties = new { data = new[] { new { id = owner.ToUpperInvariant(), type = "property" } } } } }
            : new { id = Guid.NewGuid(), type = "channel", attributes = new { channel = code, is_active = active, properties = new[] { owner } } };
        using var handler = new Pages(page => JsonSerializer.Serialize(page == 1
            ? new { data = new[] { Item("BookingCom", true, property), Item("Agoda", true, other) }, meta = new { page = 1, limit = 100, total = 3 } }
            : new { data = new[] { Item("AirBNB", false, property, viaRelationships: true) }, meta = new { page = 2, limit = 100, total = 3 } }));
        var client = new ChannexStagingClient(new HttpClient(handler));

        var channels = await client.GetPropertyChannelsAsync(ChannexEnvironment.Production, "synthetic-key", property, default);

        Assert.Equal([new ChannexChannelConnection("BookingCom", true), new ChannexChannelConnection("AirBNB", false)], channels);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r =>
        {
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Null(r.Content);
            Assert.StartsWith(ChannexStagingClient.ProductionBaseUrl + "channels?", r.RequestUri!.ToString());
            Assert.Contains("filter[property_id]=" + property, Uri.UnescapeDataString(r.RequestUri.Query));
        });
    }

    [Fact]
    public async Task MalformedListIsAnErrorNotAnEmptyList()
    {
        using var handler = new Pages(_ => """{"data":{"unexpected":true}}""");
        var client = new ChannexStagingClient(new HttpClient(handler));
        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            client.GetPropertyChannelsAsync(ChannexEnvironment.Staging, "synthetic-key", Guid.NewGuid().ToString(), default));
    }
}
