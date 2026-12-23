using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>Platform kartında gösterilen durum: anahtarın yalnız son 4 karakteri ve kayıt zamanı.</summary>
public sealed record VisionKeyInfo(bool Saved, bool Unreadable, string? Ending, DateTime? SavedAtUtc);

/// <summary>
/// Otelin Google Vision API anahtarı (docs/PASSPORT_OCR_VISION.md). KBS bilgileriyle aynı kalıp: <c>TenantIntegrationCredentials</c>
/// tablosunda bölüm <see cref="Section"/>, otel bazlı şifreli (<see cref="ISensitiveDataProtector"/>; başka otelin bağlamında
/// çözülemez). Migration yok. Anahtarı yalnız platform yöneticisi girer (TenantVisionKeyService); otel paneli bu sınıfı yazmaz.
/// Aylık başarılı okuma sayısı otelin site ayarlarında (<see cref="VisionApiKey.UsageKey"/>) tutulur.
/// </summary>
public sealed class TenantVisionKeyStore(ApplicationDbContext db, ISensitiveDataProtector protector)
{
    public const string Section = "GoogleVision";
    private const string Purpose = "vision:apikey:v1";

    private sealed record Payload(string ApiKey);

    /// <summary>Çözülmüş anahtar; kayıt yoksa ya da çözülemiyorsa (DataProtection anahtarı değişmiş) null.</summary>
    public async Task<string?> GetApiKeyAsync(CancellationToken ct = default)
    {
        var (row, key) = await ReadAsync(ct);
        return row == null ? null : key;
    }

    public async Task<VisionKeyInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var (row, key) = await ReadAsync(ct);
        if (row == null) return new VisionKeyInfo(false, false, null, null);
        return new VisionKeyInfo(true, key == null, VisionApiKey.Ending(key), row.UpdatedAt);
    }

    public async Task SaveAsync(string apiKey, CancellationToken ct = default)
    {
        if (VisionApiKey.Validate(apiKey) is { } error) throw new ArgumentException(error);
        var payload = protector.Protect(Purpose, JsonSerializer.Serialize(new Payload(VisionApiKey.Normalize(apiKey)!)));
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null)
            db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = Section, ProtectedPayload = payload, UpdatedAt = DateTime.UtcNow });
        else
        {
            row.ProtectedPayload = payload;
            row.UpdatedAt = DateTime.UtcNow;
        }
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

    public async Task<int> MonthUsageAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var key = VisionApiKey.UsageKey(utcNow);
        var value = await db.SiteSettings.AsNoTracking().Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return int.TryParse(value, out var n) && n > 0 ? n : 0;
    }

    /// <summary>Başarılı Vision çağrısından sonra bu ayın sayacını bir artırır. Yaklaşık sayaçtır: eşzamanlı iki okumada biri kaybolabilir.</summary>
    public async Task IncrementUsageAsync(DateTime utcNow, CancellationToken ct = default)
    {
        var key = VisionApiKey.UsageKey(utcNow);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = await db.SiteSettings.FirstOrDefaultAsync(s => s.Key == key, ct);
            SiteSetting? added = null;
            if (row == null)
                added = db.SiteSettings.Add(new SiteSetting { Key = key, Value = "1", Description = "Pasaport/kimlik okuma sayısı (aylık)" }).Entity;
            else
            {
                row.Value = ((int.TryParse(row.Value, out var n) && n > 0 ? n : 0) + 1).ToString();
                row.UpdatedAt = DateTime.UtcNow;
            }
            try
            {
                await db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateException) when (added != null && attempt == 0)
            {
                db.Entry(added).State = EntityState.Detached; // başka istek ayın ilk kaydını yazdı: onu artır
            }
        }
    }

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
