using System.Net;
using System.Text.Json;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexWebhookRemoteTests
{
    private static readonly Guid TenantId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private const string PropertyId = "11111111-1111-4111-8111-111111111111";
    private const string WebhookId = "22222222-2222-4222-8222-222222222222";
    private const string Callback = "https://hotel.example.test/api/channex/webhook";
    private const string Secret = "01234567890123456789012345678901";

    [Fact]
    public async Task RepeatedEnableCreatesOnceThenUpdatesOnlyManagedRecord()
    {
        var handler = new RemoteHandler();
        using var http = new HttpClient(handler);
        var service = new ChannexWebhookRemoteService(new ChannexStagingClient(http));

        var id = await service.UpsertAsync("api-key", TenantId, PropertyId, Callback, Secret, null, default);
        var same = await service.UpsertAsync("api-key", TenantId, PropertyId, Callback, Secret, id, default);

        Assert.Equal(WebhookId, id);
        Assert.Equal(id, same);
        Assert.Equal(1, handler.Creates);
        Assert.Equal(1, handler.Updates);
        Assert.Equal("booking", handler.LastPayload.GetProperty("webhook").GetProperty("event_mask").GetString());
        Assert.Equal(Secret, handler.LastPayload.GetProperty("webhook").GetProperty("headers")
            .GetProperty(ChannexWebhookRemoteService.SecretHeader).GetString());
        Assert.False(handler.LastPayload.GetProperty("webhook").GetProperty("send_data").GetBoolean());
    }

    [Fact]
    public async Task RetryAfterUncertainCreateFindsMarkerWithoutCreatingDuplicate()
    {
        var handler = new RemoteHandler { FailFirstCreateAfterAccept = true };
        using var http = new HttpClient(handler);
        var service = new ChannexWebhookRemoteService(new ChannexStagingClient(http));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.UpsertAsync("api-key", TenantId, PropertyId, Callback, Secret, null, default));

        var id = await service.UpsertAsync("api-key", TenantId, PropertyId, Callback, Secret, null, default);

        Assert.Equal(WebhookId, id);
        Assert.Equal(1, handler.Creates);
        Assert.Equal(1, handler.Updates);
    }

    [Fact]
    public async Task RemoteFailureIsReportedAndDisableDoesNotDeleteWebhook()
    {
        var handler = new RemoteHandler { Exists = true, FailUpdates = true };
        using var http = new HttpClient(handler);
        var service = new ChannexWebhookRemoteService(new ChannexStagingClient(http));
        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            service.DisableAsync("api-key", TenantId, PropertyId, Callback, Secret, WebhookId, default));
        Assert.Equal(0, handler.Deletes);
    }

    [Fact]
    public async Task ForeignKnownWebhookIsNeverUpdatedOrDisabled()
    {
        var handler = new RemoteHandler { Exists = true, ManagedTenant = Guid.NewGuid().ToString("N") };
        using var http = new HttpClient(handler);
        var service = new ChannexWebhookRemoteService(new ChannexStagingClient(http));

        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            service.UpsertAsync("api-key", TenantId, PropertyId, Callback, Secret, WebhookId, default));
        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            service.DisableAsync("api-key", TenantId, PropertyId, Callback, Secret, WebhookId, default));

        Assert.Equal(0, handler.Updates);
        Assert.Equal(0, handler.Deletes);
    }

    [Fact]
    public async Task UpdateResponseIdAloneIsNotSuccessWithoutReadbackMatch()
    {
        var handler = new RemoteHandler { Exists = true, IgnoreUpdates = true };
        using var http = new HttpClient(handler);
        var service = new ChannexWebhookRemoteService(new ChannexStagingClient(http));

        await Assert.ThrowsAsync<ChannexStagingException>(() =>
            service.UpsertAsync("api-key", TenantId, PropertyId, "https://changed.example.test/api/channex/webhook",
                Secret, WebhookId, default));
    }

    private sealed class RemoteHandler : HttpMessageHandler
    {
        public int Creates { get; private set; }
        public int Updates { get; private set; }
        public int Deletes { get; private set; }
        public bool FailFirstCreateAfterAccept { get; set; }
        public bool FailUpdates { get; set; }
        public bool Exists { get; set; }
        public bool IgnoreUpdates { get; set; }
        public string ManagedTenant { get; set; } = TenantId.ToString("N");
        public string CurrentProperty { get; set; } = PropertyId;
        public string CurrentCallback { get; set; } = Callback;
        public bool CurrentActive { get; set; } = true;
        public JsonElement LastPayload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get && path.StartsWith("webhooks?", StringComparison.Ordinal))
            {
                var data = Exists
                    ? new object[] { new {
                        type = "webhook", id = WebhookId,
                        attributes = new { callback_url = CurrentCallback, event_mask = "booking", is_active = CurrentActive,
                            request_params = new Dictionary<string, string> { [ChannexWebhookRemoteService.ManagedTenantParameter] = ManagedTenant } },
                        relationships = new { property = new { data = new { type = "property", id = CurrentProperty } } }
                    } }
                    : [];
                return Json(new { data, meta = new { page = 1, limit = 100, total = data.Length } });
            }
            if (request.Content != null)
            {
                using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                LastPayload = json.RootElement.Clone();
            }
            if (request.Method == HttpMethod.Post && path == "webhooks")
            {
                Creates++;
                Exists = true;
                ApplyPayload();
                if (FailFirstCreateAfterAccept)
                {
                    FailFirstCreateAfterAccept = false;
                    throw new HttpRequestException("uncertain create");
                }
                return Json(new { data = new { type = "webhook", id = WebhookId } }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path == $"webhooks/{WebhookId}")
            {
                Updates++;
                if (FailUpdates) return Json(new { errors = new { code = "temporary_error" } }, HttpStatusCode.ServiceUnavailable);
                Exists = true;
                if (!IgnoreUpdates) ApplyPayload();
                return Json(new { data = new { type = "webhook", id = WebhookId } });
            }
            if (request.Method == HttpMethod.Delete) Deletes++;
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private void ApplyPayload()
        {
            var webhook = LastPayload.GetProperty("webhook");
            CurrentProperty = webhook.GetProperty("property_id").GetString()!;
            CurrentCallback = webhook.GetProperty("callback_url").GetString()!;
            CurrentActive = webhook.GetProperty("is_active").GetBoolean();
            ManagedTenant = webhook.GetProperty("request_params")
                .GetProperty(ChannexWebhookRemoteService.ManagedTenantParameter).GetString()!;
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
