using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>Google Vision çağrısının sonucu (anahtar testi ve okuma hatası için ortak sınıflandırma).</summary>
public enum VisionErrorKind
{
    None,
    InvalidKey,
    ApiDisabled,
    BillingDisabled,
    KeyRestricted,
    Quota,
    Network,
    Unknown
}

public sealed record VisionKeyCheck(VisionErrorKind Kind, string Message)
{
    public bool Ok => Kind == VisionErrorKind.None;
}

/// <summary>Vision hatası. İleti yalnız sınıflandırmadır: anahtar ve Google'ın ham metni (proje numarası içerir) taşınmaz.</summary>
public sealed class VisionApiException(VisionErrorKind kind, int? httpStatus)
    : Exception($"Google Vision hatası: {kind}" + (httpStatus is { } s ? $" (HTTP {s})" : ""))
{
    public VisionErrorKind Kind { get; } = kind;
    public int? HttpStatus { get; } = httpStatus;
}

/// <summary>Otelin API anahtarıyla Google Vision REST çağrıları. Anahtar yalnız <c>x-goog-api-key</c> başlığında gider, adreste asla.</summary>
public interface IGoogleVisionApi
{
    /// <summary>Belge metni (DOCUMENT_TEXT_DETECTION); PDF'te yalnız ilk sayfa. Hata <see cref="VisionApiException"/>.</summary>
    Task<string?> DetectTextAsync(string apiKey, byte[] content, bool isPdf, CancellationToken cancellationToken = default);

    /// <summary>Gömülü küçük beyaz görselle en küçük gerçek çağrı; sonuç Türkçe ve anahtarı içermez.</summary>
    Task<VisionKeyCheck> CheckKeyAsync(string apiKey, CancellationToken cancellationToken = default);
}

public sealed class GoogleVisionRestApi(HttpClient http) : IGoogleVisionApi
{
    public static readonly Uri BaseAddress = new("https://vision.googleapis.com/");
    private const string ApiKeyHeader = "x-goog-api-key";
    // Gövde HTML değil; base64'teki '+' ve '/' kaçışsız gider.
    private static readonly JsonSerializerOptions BodyJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // 32x16 beyaz gri tonlu PNG (74 bayt). Metin içermez; Vision boş yanıt döner, anahtar/API/faturalandırma denetlenmiş olur.
    public static readonly byte[] TestImage = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAACAAAAAQCAAAAABSayKFAAAAEUlEQVR42mP4TwAwjCoYSQoAEOL+EHHR9e0AAAAASUVORK5CYII=");

    public async Task<string?> DetectTextAsync(string apiKey, byte[] content, bool isPdf, CancellationToken cancellationToken = default)
    {
        var base64 = Convert.ToBase64String(content);
        var (path, body) = isPdf
            ? ("v1/files:annotate", new JsonObject
            {
                ["requests"] = new JsonArray(new JsonObject
                {
                    ["inputConfig"] = new JsonObject { ["content"] = base64, ["mimeType"] = "application/pdf" },
                    ["features"] = new JsonArray(new JsonObject { ["type"] = "DOCUMENT_TEXT_DETECTION" }),
                    ["pages"] = new JsonArray(1)
                })
            })
            : ("v1/images:annotate", ImageRequest(base64, "DOCUMENT_TEXT_DETECTION"));

        var json = await SendAsync(apiKey, path, body, cancellationToken);
        var first = json?["responses"]?[0];
        if (isPdf) first = first?["responses"]?[0];
        if (first?["error"] is JsonObject error) throw new VisionApiException(VisionErrorMapper.Classify(null, error), null);
        return first?["fullTextAnnotation"]?["text"]?.GetValue<string>();
    }

    public async Task<VisionKeyCheck> CheckKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await SendAsync(apiKey, "v1/images:annotate",
                ImageRequest(Convert.ToBase64String(TestImage), "TEXT_DETECTION"), cancellationToken);
            if (json?["responses"]?[0]?["error"] is JsonObject error)
                return VisionErrorMapper.Check(VisionErrorMapper.Classify(null, error), null);
            return VisionErrorMapper.Check(VisionErrorKind.None, 200);
        }
        catch (VisionApiException ex)
        {
            return VisionErrorMapper.Check(ex.Kind, ex.HttpStatus);
        }
    }

    private static JsonObject ImageRequest(string base64, string feature) => new()
    {
        ["requests"] = new JsonArray(new JsonObject
        {
            ["image"] = new JsonObject { ["content"] = base64 },
            ["features"] = new JsonArray(new JsonObject { ["type"] = feature, ["maxResults"] = 1 })
        })
    };

    private async Task<JsonNode?> SendAsync(string apiKey, string path, JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(http.BaseAddress ?? BaseAddress, path))
        {
            Content = new StringContent(body.ToJsonString(BodyJson), Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation(ApiKeyHeader, apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Zaman aşımı, DNS, TLS, bağlantı reddi: ağ hatası. İstisnanın kendisi taşınmaz (adres/başlık ayrıntısı).
            throw new VisionApiException(VisionErrorKind.Network, null);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            try { json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
            catch (JsonException) { }
            if (!response.IsSuccessStatusCode)
                throw new VisionApiException(VisionErrorMapper.Classify(response.StatusCode, json?["error"] as JsonObject), (int)response.StatusCode);
            return json;
        }
    }
}

/// <summary>Google hata gövdesini (ErrorInfo.reason, status, ileti) sınıflandırır ve platform yöneticisine Türkçe açıklar.</summary>
public static class VisionErrorMapper
{
    public static VisionErrorKind Classify(HttpStatusCode? status, JsonObject? error)
    {
        var reasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (error?["details"] is JsonArray details)
            foreach (var detail in details)
                if (detail?["reason"]?.GetValueKind() == JsonValueKind.String) reasons.Add(detail["reason"]!.GetValue<string>());
        var grpcStatus = error?["status"]?.GetValueKind() == JsonValueKind.String ? error["status"]!.GetValue<string>() : "";
        var code = error?["code"]?.GetValueKind() == JsonValueKind.Number ? error["code"]!.GetValue<int>() : 0;
        var message = (error?["message"]?.GetValueKind() == JsonValueKind.String ? error["message"]!.GetValue<string>() : "").ToLowerInvariant();

        if (reasons.Contains("API_KEY_INVALID") || reasons.Contains("API_KEY_EXPIRED")
            || message.Contains("api key not valid") || message.Contains("api key expired"))
            return VisionErrorKind.InvalidKey;
        if (reasons.Contains("BILLING_DISABLED") || message.Contains("billing"))
            return VisionErrorKind.BillingDisabled;
        if (reasons.Contains("SERVICE_DISABLED") || reasons.Contains("ACCESS_NOT_CONFIGURED")
            || message.Contains("has not been used in project") || message.Contains("it is disabled"))
            return VisionErrorKind.ApiDisabled;
        if (reasons.Any(r => r.StartsWith("API_KEY_", StringComparison.OrdinalIgnoreCase) && r.EndsWith("_BLOCKED", StringComparison.OrdinalIgnoreCase))
            || message.Contains("are blocked"))
            return VisionErrorKind.KeyRestricted;
        if (status == HttpStatusCode.TooManyRequests || grpcStatus == "RESOURCE_EXHAUSTED" || code == 8
            || reasons.Contains("RATE_LIMIT_EXCEEDED") || reasons.Contains("RESOURCE_EXHAUSTED"))
            return VisionErrorKind.Quota;
        if (status == HttpStatusCode.Unauthorized || grpcStatus == "UNAUTHENTICATED" || code == 16)
            return VisionErrorKind.InvalidKey;
        if (status == HttpStatusCode.Forbidden || grpcStatus == "PERMISSION_DENIED" || code == 7)
            return VisionErrorKind.KeyRestricted;
        return VisionErrorKind.Unknown;
    }

    public static VisionKeyCheck Check(VisionErrorKind kind, int? httpStatus) => new(kind, kind switch
    {
        VisionErrorKind.None => "Bağlantı başarılı: Google Vision bu anahtarla çalışıyor.",
        VisionErrorKind.InvalidKey => "Anahtar geçersiz: Google bu API anahtarını tanımadı. Anahtarı Google Cloud Console'dan yeniden kopyalayın.",
        VisionErrorKind.ApiDisabled => "Vision API kapalı: projede Cloud Vision API etkin değil. Google Cloud Console > API'ler ve Hizmetler'den açın (açıldıktan sonra birkaç dakika sürebilir).",
        VisionErrorKind.BillingDisabled => "Faturalandırma kapalı: Google Cloud projesine bir faturalandırma hesabı bağlayın.",
        VisionErrorKind.KeyRestricted => "Anahtar bu sunucudan Cloud Vision API'yi kullanamıyor: anahtar kısıtlamalarında Cloud Vision API seçili olmalı; IP/site kısıtlaması varsa sunucuyu engellememeli.",
        VisionErrorKind.Quota => "Google Vision kotası aşıldı ya da çok sık istek gönderildi. Biraz sonra yeniden deneyin.",
        VisionErrorKind.Network => "Ağ hatası: Google Vision'a ulaşılamadı. Sunucunun internet bağlantısını kontrol edip yeniden deneyin.",
        _ => "Google Vision beklenmeyen bir hata döndürdü" + (httpStatus is { } s ? $" (HTTP {s})" : "") + ". Biraz sonra yeniden deneyin."
    });
}
