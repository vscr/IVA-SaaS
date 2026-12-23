using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Controllers.Api;

[ApiController]
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[EnableRateLimiting("channexWebhookByIp")]
[Route("api/channex/webhook")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ChannexWebhookController(
    IOptions<ChannexOptions> configured,
    ITenantContext tenant,
    ChannexWebhookQueue queue,
    ApplicationDbContext db,
    IModuleService modules) : ControllerBase
{
    public const string SecretHeader = "X-Channex-Webhook-Secret";
    private static readonly HashSet<string> BookingEvents = new(StringComparer.OrdinalIgnoreCase)
    {
        "booking", "booking_new", "booking_modification", "booking_cancellation", "non_acked_booking"
    };

    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(16 * 1024)]
    public async Task<IActionResult> Receive([FromBody] ChannexWebhookEnvelope body, CancellationToken ct)
    {
        var options = configured.Value;
        // Per-tenant activation only. No global deployment switch and no separate connection toggle: the
        // authoritative gate is the granted module plus the platform activation flag re-checked below.
        if (!tenant.IsResolved
            || string.IsNullOrWhiteSpace(options.WebhookSecret)
            || !await modules.IsEnabledAsync(IVA.HotelManagement.Core.Constants.ModuleKeys.ChannelChannex))
            return NotFound();

        var activation = await db.Tenants.AsNoTracking().Where(t => t.Id == tenant.Tenant.Id)
            .Select(t => new { t.ChannexWebhookEnabled, t.ChannexWebhookPropertyId, t.ChannexWebhookCallbackUrl })
            .SingleOrDefaultAsync(ct);
        if (activation?.ChannexWebhookEnabled != true
            || !string.Equals(activation.ChannexWebhookPropertyId, options.PropertyId, StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(activation.ChannexWebhookCallbackUrl, UriKind.Absolute, out var callback)
            || !string.Equals(callback.Host, Request.Host.Host, StringComparison.OrdinalIgnoreCase))
            return NotFound();

        if (!SecretMatches(Request.Headers[SecretHeader].ToString(), options.WebhookSecret))
            return Unauthorized();

        if (!Guid.TryParse(body.PropertyId, out var receivedProperty)
            || !Guid.TryParse(options.PropertyId, out var expectedProperty)
            || receivedProperty != expectedProperty)
            return NotFound();

        // Webhook payloads are untrusted and can arrive out of order. They only wake the authoritative
        // revision-feed pull; no booking fields from this envelope are applied directly.
        if (string.IsNullOrWhiteSpace(body.Event)) return BadRequest();
        if (BookingEvents.Contains(body.Event)) queue.TryEnqueue(tenant.Tenant.Id);
        return Accepted();
    }

    internal static bool SecretMatches(string supplied, string expected)
    {
        if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(expected)) return false;
        var left = Encoding.UTF8.GetBytes(supplied);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}

public sealed class ChannexWebhookEnvelope
{
    [JsonPropertyName("event")]
    public string Event { get; set; } = "";

    [JsonPropertyName("property_id")]
    public string PropertyId { get; set; } = "";

    [JsonPropertyName("timestamp")]
    public DateTimeOffset? Timestamp { get; set; }
}
