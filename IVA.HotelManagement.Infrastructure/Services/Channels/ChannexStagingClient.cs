using System.Net;
using System.Text;
using System.Text.Json;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Channex API transport for the two fixed hosts (Staging, Production). Production code passes the
/// environment on every call from the same options object as the API key, so a key is never sent to the other
/// environment. The environment-less overloads are staging-only conveniences (tests/tools). Non-idempotent
/// creates are never retried automatically.</summary>
public sealed class ChannexStagingClient(HttpClient httpClient)
{
    public const string StagingBaseUrl = "https://staging.channex.io/api/v1/";
    public const string ProductionBaseUrl = "https://app.channex.io/api/v1/";
    public const string BaseUrl = StagingBaseUrl;

    public static string BaseUrlFor(ChannexEnvironment environment) => environment switch
    {
        ChannexEnvironment.Staging => StagingBaseUrl,
        ChannexEnvironment.Production => ProductionBaseUrl,
        _ => throw new ChannexStagingException("Channex ortamı yalnız Staging veya Production olabilir.")
    };

    public Task<IReadOnlyList<ChannexTestProperty>> GetPropertiesAsync(string apiKey, CancellationToken cancellationToken) =>
        GetPropertiesAsync(ChannexEnvironment.Staging, apiKey, cancellationToken);

    public Task<ChannexInventory> GetInventoryAsync(string apiKey, ChannexTestProperty property, CancellationToken cancellationToken) =>
        GetInventoryAsync(ChannexEnvironment.Staging, apiKey, property, cancellationToken);

    public Task<JsonElement> SendAsync(HttpMethod method, string path, string apiKey, object? body, CancellationToken cancellationToken) =>
        SendAsync(ChannexEnvironment.Staging, method, path, apiKey, body, cancellationToken);

    public async Task<IReadOnlyList<ChannexTestProperty>> GetPropertiesAsync(ChannexEnvironment environment, string apiKey, CancellationToken cancellationToken)
    {
        using var document = await GetAsync(environment, "properties/options", apiKey, cancellationToken);
        return document.RootElement.GetProperty("data").EnumerateArray().Select(item =>
        {
            var attributes = item.GetProperty("attributes");
            return new ChannexTestProperty(Id(item), Text(attributes, "title"), Text(attributes, "currency"));
        }).ToArray();
    }

    /// <summary>Read the property's connected-channel count from the detailed endpoint. A missing
    /// count is not evidence of zero channels and must fail a rate-plan migration closed.</summary>
    public async Task<int> GetConnectedChannelCountAsync(ChannexEnvironment environment, string apiKey,
        ChannexTestProperty property, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(property.Id, out var id))
            throw new ChannexStagingException("Geçerli bir Channex oteli seçin.");
        using var document = await GetAsync(environment, $"properties/{id:D}", apiKey, cancellationToken);
        var data = document.RootElement.GetProperty("data");
        if (!SameId(Id(data), property.Id))
            throw new ChannexStagingException("Channex oteli geri okuması farklı property döndürdü.");
        var attributes = data.GetProperty("attributes");
        if (!attributes.TryGetProperty("acc_channels_count", out var count) || !count.TryGetInt32(out var value) || value < 0)
            throw new ChannexStagingException("Channex bağlı kanal sayısı doğrulanamadı; fiyat planı geçişi durduruldu.");
        return value;
    }

    /// <summary>YALNIZ OKUMA (22.11.2026, Kanal Yönetimi "Bağlı siteler"): property'ye bağlı kanal bağlantıları,
    /// <c>GET channels?filter[property_id]=…</c>. Yalnız adaptör kodu ve etkinlik döner; başlık, ayar, eşleme ve kimlikler
    /// dışarı çıkmaz. Filtre yok sayılsa bile başka property'nin kanalı alınmaz. Eşitleme/ARI/kuyruk bu çağrıyı kullanmaz.</summary>
    public async Task<IReadOnlyList<ChannexChannelConnection>> GetPropertyChannelsAsync(ChannexEnvironment environment, string apiKey,
        string propertyId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(propertyId, out var id))
            throw new ChannexStagingException("Geçerli bir Channex oteli seçin.");
        var property = id.ToString("D");
        var result = new List<ChannexChannelConnection>();
        var seen = 0;
        for (var page = 1; page <= 10; page++)
        {
            using var document = await GetAsync(environment,
                $"channels?filter[property_id]={property}&pagination[page]={page}&pagination[limit]=100", apiKey, cancellationToken);
            if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                throw new ChannexStagingException("Channex kanal listesi okunamadı.");
            foreach (var item in data.EnumerateArray())
            {
                seen++;
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("attributes", out var attributes)
                    || attributes.ValueKind != JsonValueKind.Object || !BelongsTo(item, attributes, property)) continue;
                var code = attributes.TryGetProperty("channel", out var channel) && channel.ValueKind == JsonValueKind.String
                    ? channel.GetString()!.Trim() : "";
                var active = attributes.TryGetProperty("is_active", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (code.Length is > 0 and <= 80) result.Add(new ChannexChannelConnection(code, active));
            }
            // meta.total yoksa tek sayfa kabul edilir; boş sayfa döngüyü bitirir.
            if (!document.RootElement.TryGetProperty("meta", out var meta) || !meta.TryGetProperty("total", out var totalValue)
                || !totalValue.TryGetInt32(out var total) || seen >= total || data.GetArrayLength() == 0)
                return result;
        }
        throw new ChannexStagingException("Channex kanal listesi tam olarak okunamadı.");
    }

    private static bool BelongsTo(JsonElement item, JsonElement attributes, string property)
    {
        static bool Same(JsonElement value, string property) =>
            value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out var id) && id.ToString("D") == property;
        if (attributes.TryGetProperty("properties", out var ids) && ids.ValueKind == JsonValueKind.Array)
            return ids.EnumerateArray().Any(v => Same(v, property));
        return item.TryGetProperty("relationships", out var relationships) && relationships.ValueKind == JsonValueKind.Object
            && relationships.TryGetProperty("properties", out var related) && related.ValueKind == JsonValueKind.Object
            && related.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array
            && list.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("id", out var rid) && Same(rid, property));
    }

    public async Task<ChannexInventory> GetInventoryAsync(ChannexEnvironment environment, string apiKey, ChannexTestProperty property, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(property.Id, out var propertyId))
            throw new ChannexStagingException("Geçerli bir test oteli seçin.");
        var rooms = await GetCollectionAsync(environment, "room_types", propertyId, apiKey, cancellationToken);
        var rates = await GetCollectionAsync(environment, "rate_plans", propertyId, apiKey, cancellationToken);
        var roomTypes = rooms.Select(item =>
        {
            var attributes = item.GetProperty("attributes");
            return new ChannexTestRoomType(Id(item), RelationshipId(item, "property"), Text(attributes, "title"),
                attributes.GetProperty("count_of_rooms").GetInt32(),
                attributes.GetProperty("occ_adults").GetInt32(), Text(attributes, "room_kind"));
        }).ToArray();
        var ratePlans = rates.Select(item =>
        {
            var attributes = item.GetProperty("attributes");
            return new ChannexTestRatePlan(Id(item), RelationshipId(item, "property"),
                RelationshipId(item, "room_type"), Text(attributes, "title"),
                Text(attributes, "currency"), Text(attributes, "sell_mode"), Text(attributes, "rate_mode"), ReadRateOptions(attributes),
                Text(attributes, "meal_type") is { Length: > 0 } meal ? meal : null);
        }).ToArray();
        // Reject unrelated inventory even if the upstream filter is ignored.
        if (roomTypes.Any(r => !SameId(r.PropertyId, property.Id)) ||
            ratePlans.Any(r => !SameId(r.PropertyId, property.Id) || !roomTypes.Any(room => SameId(room.Id, r.RoomTypeId))))
            throw new ChannexStagingException("Oda/fiyat planı ilişkileri seçilen otelle uyuşmuyor. Envanteri yeniden okuyun.");
        return new ChannexInventory(property, roomTypes, ratePlans);
    }

    private async Task<List<JsonElement>> GetCollectionAsync(ChannexEnvironment environment, string resource, Guid propertyId, string apiKey, CancellationToken cancellationToken)
    {
        var items = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var page = 1; page <= 100; page++)
        {
            using var document = await GetAsync(environment, $"{resource}?filter[property_id]={propertyId:D}&pagination[page]={page}&pagination[limit]=100", apiKey, cancellationToken);
            var data = document.RootElement.GetProperty("data");
            foreach (var item in data.EnumerateArray())
            {
                if (!seen.Add(Id(item)))
                    throw new ChannexStagingException("Channex envanterinde tekrarlanan kayıt bulundu. Yeniden deneyin.");
                items.Add(item.Clone());
            }
            var total = document.RootElement.GetProperty("meta").GetProperty("total").GetInt32();
            if (items.Count >= total) return items;
            if (data.GetArrayLength() == 0) break;
        }
        throw new ChannexStagingException("Channex envanteri tam olarak okunamadı. Yeniden deneyin.");
    }

    private async Task<JsonDocument> GetAsync(ChannexEnvironment environment, string path, string apiKey, CancellationToken cancellationToken)
        => JsonDocument.Parse((await SendAsync(environment, HttpMethod.Get, path, apiKey, null, cancellationToken)).GetRawText());

    public async Task<JsonElement> SendAsync(ChannexEnvironment environment, HttpMethod method, string path, string apiKey, object? body, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 2048 || apiKey.Any(char.IsControl))
            throw new ChannexStagingException("Geçerli bir Channex API anahtarı girin.");

        var baseUrl = BaseUrlFor(environment);
        var json = body == null ? null : JsonSerializer.Serialize(body);
        if (json != null && Encoding.UTF8.GetByteCount(json) >= 9_000_000)
            throw new ChannexStagingException("Channex isteği çok büyük. Tarih aralığını küçültün.");
        var retryable = method == HttpMethod.Get || method == HttpMethod.Put || path is "availability" or "restrictions" || path.EndsWith("/ack");
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, baseUrl + path);
            request.Headers.Add("user-api-key", apiKey.Trim());
            if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try { response = await httpClient.SendAsync(request, cancellationToken); }
            catch (HttpRequestException) when (retryable && attempt < 2)
            { await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << attempt)), cancellationToken); continue; }
            using (response)
            {
                // ARI 429 must reach the durable queue so the property pauses for a full minute;
                // an immediate HTTP retry would consume the same exhausted per-minute quota.
                var ariRateLimited = method == HttpMethod.Post && (path is "availability" or "restrictions")
                    && response.StatusCode == HttpStatusCode.TooManyRequests;
                if (retryable && !ariRateLimited && attempt < 2
                    && (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500))
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMilliseconds(250 * (1 << attempt));
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait.TotalSeconds, 0, 5)), cancellationToken);
                    continue;
                }
                var raw = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    string? code = null, details = null;
                    try
                    {
                        using var error = JsonDocument.Parse(raw);
                        if (error.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                        {
                            code = Text(errors, "code");
                            details = ValidationDetails(errors);
                        }
                    }
                    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
                    // Codes only: remote details may contain credentials or guest data.
                    if (code == null || code.Length > 80 || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) code = "api_error";
                    // A create is only PROVEN not to have happened for a definite client rejection (4xx).
                    // 5xx, 408 and 429 (and network/timeout, thrown separately) are ambiguous: the request
                    // may have been applied server-side, so callers must keep pending and never blind-retry POST.
                    var knownRejected = (int)response.StatusCode is >= 400 and < 500
                        && response.StatusCode is not (HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests);
                    var reason = details == null ? code : $"{code}: {details}";
                    var message = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? ChannexCycleHealth.ApiKeyError
                        : $"Channex HTTP {(int)response.StatusCode} ({reason}). API erişimini ve gönderilen alanları kontrol edin.";
                    throw new ChannexStagingException(message,
                        knownRejected, (int)response.StatusCode, code, details);
                }
                using var result = JsonDocument.Parse(raw);
                if (result.RootElement.TryGetProperty("meta", out var meta) && meta.TryGetProperty("warnings", out var warnings)
                    && warnings.ValueKind == JsonValueKind.Array && warnings.GetArrayLength() > 0)
                    throw new ChannexStagingException("Channex bazı değerleri kabul etmedi (warnings). Gönderim başarılı sayılmadı.");
                return result.RootElement.Clone();
            }
        }
    }

    /// <summary>
    /// Channex doğrulama hatasının (<c>errors.details</c>: alan → mesaj listesi) güvenli özeti: "title: has already been taken".
    /// Yalnız alan yolu ve kısa mesaj; ASCII harf/rakam ve az sayıda noktalama, tırnak içi değerler atılır, en çok 4 alan ve
    /// 240 karakter. Gövdenin geri kalanı (anahtar, misafir verisi, gönderilen değerler) hiçbir yere gitmez.
    /// </summary>
    public static string? ValidationDetails(JsonElement errors)
    {
        if (!errors.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object) return null;
        var parts = new List<string>();
        foreach (var field in details.EnumerateObject())
        {
            if (parts.Count == 4) break;
            var name = field.Name;
            if (name.Length is 0 or > 60 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '[' or ']'))) continue;
            var first = field.Value.ValueKind switch
            {
                JsonValueKind.Array => field.Value.EnumerateArray().FirstOrDefault(m => m.ValueKind == JsonValueKind.String),
                JsonValueKind.String => field.Value,
                _ => default
            };
            var message = first.ValueKind == JsonValueKind.String ? SafeMessage(first.GetString()!) : "";
            parts.Add(message.Length == 0 ? name : $"{name}: {message}");
        }
        if (parts.Count == 0) return null;
        var text = string.Join("; ", parts);
        return text.Length <= 240 ? text : text[..240];
    }

    private static string SafeMessage(string message)
    {
        // Tırnak içindeki değerler (gönderilen başlık, ad vb.) atılır; kalan metin yalnız güvenli karakterler.
        var withoutQuoted = System.Text.RegularExpressions.Regex.Replace(message, "\"[^\"]*\"|'[^']*'", "…");
        // E-posta benzeri ya da uzun rakam dizisi (telefon, kart, kimlik) içeren sözcükler bütünüyle atılır.
        withoutQuoted = System.Text.RegularExpressions.Regex.Replace(withoutQuoted, @"\S*@\S*|\S*\d{5,}\S*", "…");
        var safe = new string(withoutQuoted.Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or ',' or '-' or '_' or '=' or '…' ? c : ' ').ToArray());
        safe = System.Text.RegularExpressions.Regex.Replace(safe, @"\s+", " ").Trim();
        return safe.Length <= 80 ? safe : safe[..80];
    }

    // Occupancy options come back richer than they are written ({id, occupancy, rate: "0.00", is_primary, ...}).
    // Only the structure is kept; the option id is preserved verbatim so an update can address the same option.
    // Also used on write responses (PUT/POST return the saved plan) as evidence of what Channex accepted.
    public static IReadOnlyList<ChannexRateOption> ReadRateOptions(JsonElement attributes)
    {
        if (!attributes.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return [];
        var result = new List<ChannexRateOption>();
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("occupancy", out var value)) continue;
            int occupancy;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) occupancy = number;
            else if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var parsed)) occupancy = parsed;
            else continue;
            var primary = option.TryGetProperty("is_primary", out var flag) && flag.ValueKind == JsonValueKind.True;
            JsonElement? id = option.TryGetProperty("id", out var raw) && raw.ValueKind is JsonValueKind.String or JsonValueKind.Number ? raw.Clone() : null;
            result.Add(new ChannexRateOption(occupancy, primary, id));
        }
        return result;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() ?? "" : "";
    private static string Id(JsonElement item) => Guid.Parse(item.GetProperty("id").GetString()!).ToString("D");
    private static string RelationshipId(JsonElement item, string name) =>
        Guid.Parse(item.GetProperty("relationships").GetProperty(name).GetProperty("data").GetProperty("id").GetString()!).ToString("D");
    private static bool SameId(string first, string second) => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}

public sealed record ChannexTestProperty(string Id, string Title, string Currency);
public sealed record ChannexTestRoomType(string Id, string PropertyId, string Title, int CountOfRooms, int Adults, string RoomKind);
public sealed record ChannexRateOption(int Occupancy, bool IsPrimary, JsonElement? Id = null);
public sealed record ChannexTestRatePlan(string Id, string PropertyId, string RoomTypeId, string Title, string Currency, string SellMode, string RateMode,
    IReadOnlyList<ChannexRateOption>? Options = null, string? MealType = null);
/// <summary>Channex kanal bağlantısının yalnız adaptör kodu (ör. BookingCom, AirBNB) ve etkinliği.</summary>
public sealed record ChannexChannelConnection(string Code, bool IsActive);
public sealed record ChannexInventory(ChannexTestProperty Property, IReadOnlyList<ChannexTestRoomType> RoomTypes, IReadOnlyList<ChannexTestRatePlan> RatePlans);
public sealed class ChannexStagingException(string message, bool isKnownRejected = false, int? httpStatus = null, string? code = null,
    string? details = null)
    : Exception(message)
{
    // The hotel's Channex lock is held by another operation; that operation or the next minute's pull does the work.
    public const string LockBusyCode = "lock_busy";
    // Kurulum tamamlanmamış (oda tipi yok ya da hiçbiri eşlenmemiş): bir yapılandırma durumu, hata değil.
    // Panel bunu kurulum adımlarında gösterir; worker uyarıyı seyreltir.
    public const string SetupIncompleteCode = "setup_incomplete";
    public bool IsKnownRejected { get; } = isKnownRejected;
    // Safe to log: the HTTP status and the validated Channex error code. The message can name rooms; the remote
    // body, keys and guest data never reach either.
    public int? HttpStatus { get; } = httpStatus;
    public string? Code { get; } = code;
    /// <summary>Doğrulama hatasının güvenli özeti (alan yolu + kısa mesaj; bkz. ChannexStagingClient.ValidationDetails).</summary>
    public string? Details { get; } = details;
    public bool IsLockBusy => Code == LockBusyCode;
    public bool IsSetupIncomplete => Code == SetupIncompleteCode;
    // 5xx, 408 and 429 carry no verdict on the request; the next pull repeats it.
    public bool IsTransientRemote => HttpStatus != null && !IsKnownRejected;
}
