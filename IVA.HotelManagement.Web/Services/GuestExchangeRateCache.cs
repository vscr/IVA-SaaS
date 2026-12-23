using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IVA.HotelManagement.Core.Helpers;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Web.Services;

public sealed record GuestExchangeRates(decimal Usd, decimal Sar, decimal Eur, string UpdatedAt)
{
    public static GuestExchangeRates Empty { get; } = new(0, 0, 0, "");
}

/// <summary>Sağlayıcı çağrısının sonucu: kurlar (başarısızsa boş) ve sağlayıcının hata türü (anahtar içermez).</summary>
public sealed record ExchangeRateFetch(GuestExchangeRates Rates, string? ErrorType)
{
    public bool Ok => Rates.Usd > 0 && Rates.Sar > 0 && Rates.Eur > 0;
}

// The user approved hourly ExchangeRate-API refresh on 28.10.2026. API keys are never cache keys/output/logs.
// Public pages do not await the provider: only their asynchronous rates endpoint uses this service.
// 16.11.2026 (docs/EXCHANGE_RATES_PLATFORM.md): each hotel's key is stored encrypted and entered only by the platform owner on
// the hotel's platform detail page. When the hotel has that key, guest pages read the hotel's stored rates
// (ExchangeRateRefreshWorker writes them hourly with that hotel's key) and never call the provider. Until then a legacy
// plain-text hotel key (entered on the removed hotel-panel screen) keeps the pre-16.11 per-hotel guest behaviour.
public sealed class GuestExchangeRateCache(IHttpClientFactory clients, IMemoryCache cache, TimeProvider? time = null)
{
    public const string ClientName = "GuestExchangeRates";
    // A separate opt-in leaves old rates intact while defaulting existing hotels to off, without a migration.
    public const string EnabledKey = ExchangeRateApiKey.GuestDisplaySettingKey;
    public static readonly string[] StoredRateKeys = ["exchange_rate_usd", "exchange_rate_sar", "exchange_rate_eur", "exchange_rate_updated_at"];
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> gates = new();
    private sealed record Entry(GuestExchangeRates Rates, DateTimeOffset Until);

    /// <param name="managedKeyActive">Otelin şifreli (platformun girdiği) anahtarı kayıtlı: eski düz metin anahtar yok sayılır, saklanan kurlar döner.</param>
    public async Task<GuestExchangeRates> GetAsync(Guid tenantId, IReadOnlyDictionary<string, string?> settings,
        CancellationToken cancellationToken = default, bool managedKeyActive = false)
    {
        if (tenantId == Guid.Empty || !string.Equals(settings.GetValueOrDefault(EnabledKey), "true", StringComparison.OrdinalIgnoreCase))
            return GuestExchangeRates.Empty;
        var apiKey = managedKeyActive ? "" : settings.GetValueOrDefault(ExchangeRateApiKey.LegacyTenantSettingKey)?.Trim() ?? "";
        var signature = apiKey.Length > 0 ? apiKey : string.Join('|', StoredRateKeys.Select(k => settings.GetValueOrDefault(k)));
        var key = (nameof(GuestExchangeRateCache), tenantId, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))));
        bool TryCached(out GuestExchangeRates rates)
        {
            if (cache.TryGetValue(key, out Entry? entry) && entry!.Until > clock.GetUtcNow())
            { rates = entry.Rates; return true; }
            rates = GuestExchangeRates.Empty; return false;
        }
        if (TryCached(out var result)) return result;
        var gate = gates.GetOrAdd(tenantId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (TryCached(out result)) return result;
            if (apiKey.Length == 0)
            {
                // Preserve stored rates (hourly refreshed with the hotel's own key) without any provider request.
                result = StoredRates(settings);
            }
            else
            {
                // A visitor closing a tab must not poison the shared hour's result for other visitors.
                result = (await FetchAsync(apiKey, TimeSpan.FromSeconds(1), CancellationToken.None)).Rates;
            }
            // Failure is cached for the same hour too: at most one provider attempt per tenant/key/hour.
            cache.Set(key, new Entry(result, clock.GetUtcNow().AddHours(1)), TimeSpan.FromHours(1));
            return result;
        }
        finally { gate.Release(); }
    }

    /// <summary>Otelin ayarlarında saklanan kurlar (geçersiz değer 0).</summary>
    public static GuestExchangeRates StoredRates(IReadOnlyDictionary<string, string?> settings) =>
        new(Parse(settings.GetValueOrDefault("exchange_rate_usd")), Parse(settings.GetValueOrDefault("exchange_rate_sar")),
            Parse(settings.GetValueOrDefault("exchange_rate_eur")), settings.GetValueOrDefault("exchange_rate_updated_at") ?? "");

    /// <summary>
    /// Tek sağlayıcı çağrısı (USD tabanlı; TRY'ye çevrilir). Önbelleksizdir: saatlik işçi, platform kartındaki "Kaydet" ve "Bağlantıyı test et" kullanır.
    /// Sağlayıcı yanıtı ya da istisnası anahtarı içerebilir: hiçbiri günlüğe yazılmaz ya da döndürülmez, yalnız hata türü.
    /// </summary>
    public async Task<ExchangeRateFetch> FetchAsync(string apiKey, TimeSpan deadline, CancellationToken cancellationToken = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(deadline);
            using var response = await clients.CreateClient(ClientName).GetAsync(
                "https://v6.exchangerate-api.com/v6/" + Uri.EscapeDataString(apiKey) + "/latest/USD", timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            JsonDocument? json = null;
            try { json = JsonDocument.Parse(body); } catch (JsonException) when (!response.IsSuccessStatusCode) { }
            using (json)
            {
                var root = json?.RootElement;
                if (root is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("result", out var resultValue)
                    && resultValue.ValueKind == JsonValueKind.String && resultValue.GetString() == "error")
                    return new(GuestExchangeRates.Empty, ErrorType(r));
                if (!response.IsSuccessStatusCode || root == null) return new(GuestExchangeRates.Empty, "unavailable");
                var success = root.Value;
                if (success.GetProperty("result").GetString() != "success") throw new JsonException();
                var rates = success.GetProperty("conversion_rates");
                var divisor = rates.GetProperty("TRY").GetDecimal();
                var sar = rates.GetProperty("SAR").GetDecimal();
                var eur = rates.GetProperty("EUR").GetDecimal();
                if (divisor <= 0 || sar <= 0 || eur <= 0) throw new JsonException();
                var result = new GuestExchangeRates(Valid(1m / divisor), Valid(sar / divisor), Valid(eur / divisor), clock.GetUtcNow().ToString("O"));
                if (result.Usd == 0 || result.Sar == 0 || result.Eur == 0) throw new JsonException();
                return new(result, null);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return new(GuestExchangeRates.Empty, "unavailable");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or OverflowException or FormatException)
        {
            return new(GuestExchangeRates.Empty, "malformed");
        }
    }

    // Sağlayıcının belgelenmiş hata türleri; bilinmeyen değer "error" olur (serbest metin geri verilmez).
    private static string ErrorType(JsonElement root) =>
        root.TryGetProperty("error-type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() is "invalid-key" or "inactive-account" or "quota-reached" or "malformed-request" or "unsupported-code"
            ? type.GetString()! : "error";

    private static decimal Parse(string? value) => decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? Valid(n) : 0;
    private static decimal Valid(decimal value) => value is > 0.000001m and <= 100m ? value : 0;
}
