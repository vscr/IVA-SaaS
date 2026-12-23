using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>Platform kartında gösterilen durum: anahtarın yalnız son 4 karakteri ve kayıt zamanı.</summary>
public sealed record ExchangeRateKeyInfo(bool Saved, bool Unreadable, string? Ending, DateTime? SavedAtUtc);

/// <summary>
/// Otelin ExchangeRate-API anahtarı (docs/EXCHANGE_RATES_PLATFORM.md). Google Vision anahtarıyla aynı kalıp:
/// <c>TenantIntegrationCredentials</c> tablosunda bölüm <see cref="Section"/>, otel bazlı şifreli (<see cref="ISensitiveDataProtector"/>;
/// başka otelin bağlamında çözülemez). Migration yok. Anahtarı yalnız platform yöneticisi girer (TenantExchangeRateKeyService);
/// otel paneli bu sınıfı yazmaz, yalnız <see cref="HasKeyAsync"/> ile "kurlar otomatik mi"yi sorar.
/// </summary>
public sealed class TenantExchangeRateKeyStore(ApplicationDbContext db, ISensitiveDataProtector protector) : ITenantExchangeRateKey
{
    public const string Section = "ExchangeRateApi";
    private const string Purpose = "fxrate:apikey:v1";

    private sealed record Payload(string ApiKey);

    public async Task<bool> HasKeyAsync(CancellationToken ct = default) =>
        protector.IsConfigured && await db.TenantIntegrationCredentials.AsNoTracking().AnyAsync(c => c.Section == Section, ct);

    public async Task<string?> GetApiKeyAsync(CancellationToken ct = default)
    {
        var (row, key) = await ReadAsync(ct);
        return row == null ? null : key;
    }

    public async Task<ExchangeRateKeyInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var (row, key) = await ReadAsync(ct);
        if (row == null) return new ExchangeRateKeyInfo(false, false, null, null);
        return new ExchangeRateKeyInfo(true, key == null, ExchangeRateApiKey.Ending(key), row.UpdatedAt);
    }

    /// <summary>
    /// Anahtarı şifreli kaydeder. Otelde eski panelden kalmış düz metin anahtar (<see cref="ExchangeRateApiKey.LegacyTenantSettingKey"/>)
    /// varsa aynı işlemde silinir: artık yerine bu kayıt geçer ve düz metin gizli bilgi veritabanında kalmaz.
    /// </summary>
    public async Task SaveAsync(string apiKey, CancellationToken ct = default)
    {
        if (ExchangeRateApiKey.Validate(apiKey) is { } error) throw new ArgumentException(error);
        if (!protector.IsConfigured) throw new InvalidOperationException("Otel bağlamı çözülmedi.");
        var payload = protector.Protect(Purpose, JsonSerializer.Serialize(new Payload(ExchangeRateApiKey.Normalize(apiKey)!)));
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null)
            db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = Section, ProtectedPayload = payload, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.ProtectedPayload = payload;
            row.UpdatedAt = DateTime.UtcNow;
        }
        db.SiteSettings.RemoveRange(await db.SiteSettings.Where(s => s.Key == ExchangeRateApiKey.LegacyTenantSettingKey).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Kaydı siler; silinecek kayıt yoksa false.</summary>
    public async Task<bool> RemoveAsync(CancellationToken ct = default)
    {
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null) return false;
        db.TenantIntegrationCredentials.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Otelde eski panelden kalmış (boş olmayan) düz metin anahtar var mı. Değerin kendisi dönmez.</summary>
    public Task<bool> HasLegacyKeyAsync(CancellationToken ct = default) =>
        db.SiteSettings.AsNoTracking().AnyAsync(s => s.Key == ExchangeRateApiKey.LegacyTenantSettingKey && s.Value != null && s.Value.Trim() != "", ct);

    private async Task<(TenantIntegrationCredential? Row, string? Key)> ReadAsync(CancellationToken ct)
    {
        if (!protector.IsConfigured) return (null, null);
        var row = await db.TenantIntegrationCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null) return (null, null);
        try
        {
            var key = JsonSerializer.Deserialize<Payload>(protector.Unprotect(Purpose, row.ProtectedPayload))?.ApiKey;
            return (row, string.IsNullOrWhiteSpace(key) ? null : key);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            return (row, null);
        }
    }
}
