using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Web.Services;

/// <summary>Platform otel detayındaki tanıtım şeridi kartının durumu; metinler yalnız özel girilmişse dolu (dil → metin).</summary>
public sealed record TenantDemoNoticeStatus(bool Enabled, IReadOnlyDictionary<string, string?> Texts);

/// <summary>
/// Tanıtım (demo) şeridi (docs/GUEST_ROOM_CARDS.md §5): yalnız platform yöneticisi açar/kapatır. Her işlem o otelin
/// bağlamında çalışır (TenantPaymentCredentialService ile aynı kalıp). Anahtarlar SiteSettings tablosuna doğrudan yazılır,
/// çünkü otel panelinin kullandığı SiteSettingService.SetValueAsync bu anahtarları reddeder. Misafir sayfaları ayarı her
/// istekte okur (ayar önbelleği yok), değişiklik bir sonraki sayfa açılışında görünür.
/// </summary>
public sealed class TenantDemoNoticeService(IServiceScopeFactory scopes, ILogger<TenantDemoNoticeService> logger)
{
    public async Task<TenantDemoNoticeStatus> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var settings = await scope.ServiceProvider.GetRequiredService<ISiteSettingService>().GetAllAsync();
        return new TenantDemoNoticeStatus(SiteDemoNotice.IsOn(settings),
            SiteDemoNotice.Languages.ToDictionary(l => l, l => settings.GetValueOrDefault(SiteDemoNotice.TextKey(l))));
    }

    public async Task SaveAsync(Guid tenantId, bool enabled, IReadOnlyDictionary<string, string?> texts, string actorEmail,
        CancellationToken ct = default)
    {
        var normalized = SiteDemoNotice.Languages.ToDictionary(l => l, l => SiteDemoNotice.NormalizeText(texts.GetValueOrDefault(l)));

        await using var scope = scopes.CreateAsyncScope();
        await BindAsync(scope.ServiceProvider, tenantId, ct);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var values = new Dictionary<string, string?> { [SiteDemoNotice.EnabledKey] = enabled ? "1" : null };
        foreach (var (lang, text) in normalized) values[SiteDemoNotice.TextKey(lang)] = text;

        var keys = values.Keys.ToList();
        var rows = await db.SiteSettings.Where(s => keys.Contains(s.Key)).ToListAsync(ct);
        foreach (var (key, value) in values)
        {
            var row = rows.FirstOrDefault(r => r.Key == key);
            if (row == null)
            {
                if (value == null) continue;
                db.SiteSettings.Add(new SiteSetting { Key = key, Value = value, Description = "Tanıtım şeridi (platform)" });
            }
            else if (row.Value != value)
            {
                row.Value = value;
                row.UpdatedAt = DateTime.UtcNow;
            }
        }
        await db.SaveChangesAsync(ct);

        // Denetim izi: platform işlemleri gibi yapılandırılmış log (ayrı denetim tablosu yok; migration'sız).
        logger.LogInformation("Platform tanıtım şeridi değişti. TenantId={TenantId}, Enabled={Enabled}, CustomTexts={CustomTexts}, Actor={Actor}",
            tenantId, enabled, string.Join(",", normalized.Where(p => p.Value != null).Select(p => p.Key)), actorEmail);
    }

    private static async Task BindAsync(IServiceProvider services, Guid tenantId, CancellationToken ct)
    {
        var tenant = services.GetRequiredService<ITenantContext>();
        if (!tenant.IsResolved)
            await services.GetRequiredService<TenantAccessService>().InitializePlatformAsync(tenantId, ct);
        else if (tenant.Tenant.Id != tenantId)
            throw new InvalidOperationException("Platform işlemi farklı tenant bağlamında çalıştırılamaz.");
    }
}
