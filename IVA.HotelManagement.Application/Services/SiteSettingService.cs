using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class SiteSettingService : ISiteSettingService
{
    private readonly ApplicationDbContext _context;

    public SiteSettingService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<string?> GetValueAsync(string key)
    {
        if (ModuleKeys.IsModuleSetting(key))
        {
            var allowed = await AllowedModulesAsync();
            var module = ModuleKeys.SettingKeys.Single(p => p.Value.Equals(key, StringComparison.OrdinalIgnoreCase)).Key;
            return allowed.Contains(module) ? "true" : "false";
        }
        var setting = await _context.SiteSettings.SingleOrDefaultAsync(s => s.Key == key);
        return setting?.Value;
    }

    public async Task<Dictionary<string, string?>> GetAllAsync()
    {
        var settings = await _context.SiteSettings
            .ToDictionaryAsync(s => s.Key, s => s.Value);
        var allowed = await AllowedModulesAsync();
        foreach (var module in ModuleKeys.SettingKeys)
            settings[module.Value] = allowed.Contains(module.Key) ? "true" : "false";
        return settings;
    }

    public async Task SetValueAsync(string key, string? value)
    {
        if (ModuleKeys.IsModuleSetting(key))
            throw new UnauthorizedAccessException("Modül yetkileri yalnız IVA Platform üzerinden yönetilebilir.");
        // Tanıtım şeridi (docs/GUEST_ROOM_CARDS.md §5) yalnız platformdan açılır/kapanır (TenantDemoNoticeService).
        if (IVA.HotelManagement.Core.Helpers.SiteDemoNotice.IsPlatformKey(key))
            throw new UnauthorizedAccessException("Tanıtım şeridi yalnız IVA Platform üzerinden yönetilebilir.");
        // Aylık pasaport okuma sayacı yalnız okuma servisince artırılır (docs/PASSPORT_OCR_VISION.md).
        if (IVA.HotelManagement.Core.Helpers.VisionApiKey.IsUsageKey(key))
            throw new UnauthorizedAccessException("Okuma sayacı otel panelinden değiştirilemez.");
        // Online ödeme sağlayıcısı (Sanal POS tasarımı §5.6) yalnız platform otel detayından seçilir (TenantPaymentCredentialService).
        if (string.Equals(key, PaymentProviders.SettingKey, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Ödeme sağlayıcısı yalnız IVA Platform üzerinden seçilebilir.");
        var setting = await _context.SiteSettings.SingleOrDefaultAsync(s => s.Key == key);
        if (setting == null)
        {
            setting = new SiteSetting { Key = key, Value = value };
            _context.SiteSettings.Add(setting);
        }
        else
        {
            setting.Value = value;
            setting.UpdatedAt = DateTime.UtcNow;
        }
        await _context.SaveChangesAsync();
    }

    private async Task<HashSet<string>> AllowedModulesAsync()
    {
        if (_context.CurrentTenantId == Guid.Empty) return new(StringComparer.OrdinalIgnoreCase);
        var json = await _context.Tenants.AsNoTracking().Where(t => t.Id == _context.CurrentTenantId)
            .Select(t => t.AllowedModulesJson).SingleOrDefaultAsync();
        return ModuleKeys.ReadEffective(json);
    }
}
