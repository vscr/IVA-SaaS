using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Platform;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Controllers.Api;

// Tanıtım sitesi → (Cloudflare Pages Function, Turnstile ve honeypot orada) → bu uç. Tarayıcı buraya doğrudan gelmez:
// CORS yok, çerez yok, antiforgery yerine Bearer token. Yalnız platform host'unda açılır (PlatformLeadIntake filtresi).
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[PlatformLeadIntake]
[EnableRateLimiting(PlatformLeadIntake.RateLimitPolicy)]
[Route("api/platform/leads")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformLeadIntakeController(PlatformLeadService leads, ILogger<PlatformLeadIntakeController> logger) : ControllerBase
{
    public const int MaxBodyBytes = 16 * 1024;
    public const string IdempotencyHeader = "Idempotency-Key";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly object Invalid = new { error = "invalid_request" };

    [HttpPost("")]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        if (Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return BadRequest(Invalid);
        LeadSubmission? body;
        try { body = await JsonSerializer.DeserializeAsync<LeadSubmission>(Request.Body, Json, ct); }
        catch (JsonException) { return BadRequest(Invalid); }
        if (body == null || !TryRoomCount(body.RoomCount, out var rooms) || !TrySubmittedAt(body.SubmittedAt, out var submitted))
            return BadRequest(Invalid);
        var key = Request.Headers[IdempotencyHeader].ToString();
        try
        {
            var receipt = await leads.ReceiveAsync(new PlatformLeadInput(body.Name, body.HotelName, body.Email, body.Phone, rooms,
                body.Message, body.Consent, body.ConsentTextVersion, body.SourcePage, submitted,
                string.IsNullOrWhiteSpace(key) ? null : key), ct);
            // Kişisel veri loglanmaz; yalnız kayıt kimliği.
            logger.LogInformation("Platform lead {LeadId} received (duplicate: {Duplicate})", receipt.Id, receipt.Duplicate);
            return StatusCode(StatusCodes.Status201Created, new { status = "received" });
        }
        catch (ArgumentException) { return BadRequest(Invalid); }
    }

    private static bool TryRoomCount(JsonElement? value, out int? rooms)
    {
        rooms = null;
        if (value is not { } element || element.ValueKind == JsonValueKind.Null) return true;
        if (element.ValueKind == JsonValueKind.Number) { if (!element.TryGetInt32(out var n)) return false; rooms = n; return true; }
        if (element.ValueKind != JsonValueKind.String) return false;
        var text = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return true;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return false;
        rooms = parsed;
        return true;
    }

    private static bool TrySubmittedAt(string? value, out DateTimeOffset? submitted)
    {
        submitted = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        submitted = parsed;
        return true;
    }

    public sealed class LeadSubmission
    {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("hotelName")] public string? HotelName { get; set; }
        [JsonPropertyName("email")] public string? Email { get; set; }
        [JsonPropertyName("phone")] public string? Phone { get; set; }
        [JsonPropertyName("roomCount")] public JsonElement? RoomCount { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("consent")] public bool? Consent { get; set; }
        [JsonPropertyName("consentTextVersion")] public string? ConsentTextVersion { get; set; }
        [JsonPropertyName("sourcePage")] public string? SourcePage { get; set; }
        [JsonPropertyName("submittedAt")] public string? SubmittedAt { get; set; }
    }
}
