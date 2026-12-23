using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

public sealed record ChannexManagedWebhook(string Id, string PropertyId, string CallbackUrl, bool IsActive, string? ManagedTenant);

/// <summary>Owns only webhook records carrying IVA's tenant marker. It never modifies unrelated
/// Channex webhooks, even when they use the same callback URL.</summary>
public sealed class ChannexWebhookRemoteService(ChannexStagingClient client)
{
    public const string ManagedTenantParameter = "iva_managed_tenant";
    public const string SecretHeader = "X-Channex-Webhook-Secret";

    public async Task<string> UpsertAsync(string apiKey, Guid tenantId, string propertyId, string callbackUrl,
        string secret, string? knownExternalId, CancellationToken ct, ChannexEnvironment environment = ChannexEnvironment.Staging)
    {
        Validate(propertyId, callbackUrl, secret);
        var payload = Payload(tenantId, propertyId, callbackUrl, secret, true);
        IReadOnlyList<ChannexManagedWebhook>? webhooks = null;

        if (!string.IsNullOrWhiteSpace(knownExternalId))
        {
            if (!Guid.TryParse(knownExternalId, out var known))
                throw new ChannexStagingException("Kayıtlı Channex webhook kimliği geçersiz.");
            webhooks = await ListAsync(environment, apiKey, ct);
            var registered = webhooks.SingleOrDefault(w => string.Equals(w.Id, known.ToString("D"), StringComparison.OrdinalIgnoreCase));
            if (registered != null)
            {
                EnsureOwned(registered, tenantId);
                var updated = await client.SendAsync(environment, HttpMethod.Put, $"webhooks/{known:D}", apiKey, payload, ct);
                var updatedId = ResponseId(updated);
                if (!string.Equals(updatedId, known.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    throw new ChannexStagingException("Channex güncelleme yanıtı beklenmeyen bir webhook kimliği döndürdü.");
                await VerifyAsync(environment, apiKey, tenantId, updatedId, propertyId, callbackUrl, true, ct);
                return updatedId;
            }
            // The stored record was removed remotely. Discover by our marker before creating,
            // which also makes an uncertain previous POST retry idempotent.
        }

        webhooks ??= await ListAsync(environment, apiKey, ct);
        var matches = webhooks
            .Where(w => string.Equals(w.ManagedTenant, tenantId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count > 1)
            throw new ChannexStagingException("IVA tarafından yönetilen birden fazla uzak webhook bulundu. Mükerrer kayıtları manuel inceleyin.");
        if (matches.Count == 1)
        {
            var updated = await client.SendAsync(environment, HttpMethod.Put, $"webhooks/{Guid.Parse(matches[0].Id):D}", apiKey, payload, ct);
            var updatedId = ResponseId(updated);
            await VerifyAsync(environment, apiKey, tenantId, updatedId, propertyId, callbackUrl, true, ct);
            return updatedId;
        }

        var created = await client.SendAsync(environment, HttpMethod.Post, "webhooks", apiKey, payload, ct);
        var createdId = ResponseId(created);
        await VerifyAsync(environment, apiKey, tenantId, createdId, propertyId, callbackUrl, true, ct);
        return createdId;
    }

    public async Task<string?> DisableAsync(string apiKey, Guid tenantId, string propertyId, string callbackUrl,
        string secret, string? externalId, CancellationToken ct, ChannexEnvironment environment = ChannexEnvironment.Staging)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return null;
        if (!Guid.TryParse(externalId, out var id))
            throw new ChannexStagingException("Kayıtlı Channex webhook kimliği geçersiz.");
        Validate(propertyId, callbackUrl, secret);
        var registered = (await ListAsync(environment, apiKey, ct)).SingleOrDefault(w =>
            string.Equals(w.Id, id.ToString("D"), StringComparison.OrdinalIgnoreCase));
        if (registered == null) return null; // Already absent remotely; local disable is complete.
        EnsureOwned(registered, tenantId);
        var updated = await client.SendAsync(environment, HttpMethod.Put, $"webhooks/{id:D}", apiKey,
            Payload(tenantId, propertyId, callbackUrl, secret, false), ct);
        var updatedId = ResponseId(updated);
        if (!string.Equals(updatedId, id.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Channex kapatma yanıtı beklenmeyen bir webhook kimliği döndürdü.");
        await VerifyAsync(environment, apiKey, tenantId, updatedId, propertyId, callbackUrl, false, ct);
        return updatedId;
    }

    private async Task VerifyAsync(ChannexEnvironment environment, string apiKey, Guid tenantId, string externalId, string propertyId,
        string callbackUrl, bool expectedActive, CancellationToken ct)
    {
        var current = (await ListAsync(environment, apiKey, ct)).SingleOrDefault(w =>
            string.Equals(w.Id, externalId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ChannexStagingException("Channex webhook işlem sonrası geri okunamadı.");
        EnsureOwned(current, tenantId);
        if (!string.Equals(current.PropertyId, Guid.Parse(propertyId).ToString("D"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(current.CallbackUrl, callbackUrl, StringComparison.OrdinalIgnoreCase)
            || current.IsActive != expectedActive)
            throw new ChannexStagingException("Channex webhook işlem sonrası property, callback veya aktiflik doğrulaması başarısız oldu.");
    }

    private static void EnsureOwned(ChannexManagedWebhook webhook, Guid tenantId)
    {
        if (!string.Equals(webhook.ManagedTenant, tenantId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            throw new ChannexStagingException("Uzak webhook IVA tenant işaretiyle eşleşmiyor; kayıt değiştirilmedi.");
    }

    private async Task<IReadOnlyList<ChannexManagedWebhook>> ListAsync(ChannexEnvironment environment, string apiKey, CancellationToken ct)
    {
        var result = new List<ChannexManagedWebhook>();
        for (var page = 1; page <= 100; page++)
        {
            var response = await client.SendAsync(environment, HttpMethod.Get, $"webhooks?pagination[page]={page}&pagination[limit]=100", apiKey, null, ct);
            var data = response.GetProperty("data");
            foreach (var item in data.EnumerateArray())
            {
                var attributes = item.GetProperty("attributes");
                var propertyId = "";
                if (item.TryGetProperty("relationships", out var relationships)
                    && relationships.TryGetProperty("property", out var property)
                    && property.TryGetProperty("data", out var propertyData)
                    && propertyData.ValueKind == JsonValueKind.Object
                    && propertyData.TryGetProperty("id", out var propertyIdElement))
                    propertyId = propertyIdElement.GetString() ?? "";
                string? marker = null;
                if (attributes.TryGetProperty("request_params", out var requestParams)
                    && requestParams.ValueKind == JsonValueKind.Object
                    && requestParams.TryGetProperty(ManagedTenantParameter, out var markerElement))
                    marker = markerElement.GetString();
                result.Add(new ChannexManagedWebhook(
                    Guid.Parse(item.GetProperty("id").GetString()!).ToString("D"),
                    propertyId,
                    attributes.GetProperty("callback_url").GetString() ?? "",
                    attributes.TryGetProperty("is_active", out var active) && active.GetBoolean(),
                    marker));
            }
            var meta = response.GetProperty("meta");
            if (result.Count >= meta.GetProperty("total").GetInt32()) return result;
            if (data.GetArrayLength() == 0) break;
        }
        throw new ChannexStagingException("Channex webhook listesi tam okunamadı. Yeniden deneyin.");
    }

    private static object Payload(Guid tenantId, string propertyId, string callbackUrl, string secret, bool active) => new
    {
        webhook = new
        {
            property_id = Guid.Parse(propertyId).ToString("D"),
            callback_url = callbackUrl,
            event_mask = "booking",
            request_params = new Dictionary<string, string> { [ManagedTenantParameter] = tenantId.ToString("N") },
            headers = new Dictionary<string, string> { [SecretHeader] = secret },
            is_active = active,
            send_data = false,
            is_global = false
        }
    };

    private static void Validate(string propertyId, string callbackUrl, string secret)
    {
        if (!Guid.TryParse(propertyId, out _)) throw new ChannexStagingException("Channex Property ID geçersiz.");
        if (!Uri.TryCreate(callbackUrl, UriKind.Absolute, out var callback) || callback.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(callback.Host) || callback.UserInfo.Length > 0)
            throw new ChannexStagingException("Webhook callback adresi geçerli bir HTTPS tenant adresi olmalıdır.");
        if (secret.Length is < 32 or > 256 || secret.Any(char.IsControl))
            throw new ChannexStagingException("Webhook gizli anahtarı geçersiz.");
    }

    private static string ResponseId(JsonElement response) =>
        Guid.Parse(response.GetProperty("data").GetProperty("id").GetString()!).ToString("D");

}
