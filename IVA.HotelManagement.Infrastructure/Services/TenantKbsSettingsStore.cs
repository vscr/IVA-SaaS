using System.Text.Json;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Otelin KBS bağlantı bilgileri: <c>TenantIntegrationCredentials</c> tablosunda bölüm <see cref="Section"/>, JSON olarak otel bazlı
/// şifreli (<see cref="ISensitiveDataProtector"/>; başka otelin bağlamında çözülemez). Heritage bunları site ayarlarında tutuyordu
/// (yetkili T.C. ve şifre MasterKey ile şifreli, tesis kodu ve bayraklar düz).
/// </summary>
public sealed class TenantKbsSettingsStore(ApplicationDbContext db, ISensitiveDataProtector protector) : IKbsSettingsStore
{
    public const string Section = "Kbs";
    private const string Purpose = "kbs:settings:v1";

    public async Task<KbsSettings> GetAsync(CancellationToken ct = default)
    {
        if (!protector.IsConfigured) return new KbsSettings();
        var row = await db.TenantIntegrationCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null) return new KbsSettings();
        try
        {
            return JsonSerializer.Deserialize<KbsSettings>(protector.Unprotect(Purpose, row.ProtectedPayload)) ?? new KbsSettings();
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            return new KbsSettings { Unreadable = true };
        }
    }

    public async Task SaveAsync(KbsSettings settings, CancellationToken ct = default)
    {
        var payload = protector.Protect(Purpose, JsonSerializer.Serialize(settings));
        var row = await db.TenantIntegrationCredentials.FirstOrDefaultAsync(c => c.Section == Section, ct);
        if (row == null)
            db.TenantIntegrationCredentials.Add(new TenantIntegrationCredential { Section = Section, ProtectedPayload = payload });
        else
        {
            row.ProtectedPayload = payload;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }
}
