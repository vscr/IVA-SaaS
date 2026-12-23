namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>
/// Single source of truth for "is Channex actively running for this tenant". There is no global
/// deployment switch: the decision is entirely per-tenant. A tenant's Channex is live only when the
/// platform-granted module is on, the platform activation succeeded (tenant.ChannexWebhookEnabled) and
/// valid connection info exists. The background worker, manual sync and the webhook endpoint all gate on
/// this, so an incomplete or closed setup never starts sync.
/// </summary>
public static class ChannexActivation
{
    public static bool IsRuntimeActive(bool moduleEnabled, bool webhookEnabled, ChannexOptions options) =>
        moduleEnabled
        && webhookEnabled
        && !string.IsNullOrWhiteSpace(options.ApiKey)
        && Guid.TryParse(options.PropertyId, out _);
}
