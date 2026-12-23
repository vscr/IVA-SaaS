using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class PermissionService : IPermissionService
{
    private readonly ApplicationDbContext _context;

    public PermissionService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<bool> HasPermissionAsync(string roleName, string permissionKey)
    {
        // Admin her şeye erişebilir
        if (roleName == "Admin") return true;

        var rp = await _context.RolePermissions
            .FirstOrDefaultAsync(x => x.RoleName == roleName && x.PermissionKey == permissionKey);

        return rp?.IsGranted ?? false;
    }

    public async Task<List<Permission>> GetAllPermissionsAsync()
    {
        return await _context.Permissions
            .OrderBy(p => p.Group)
            .ThenBy(p => p.SortOrder)
            .ToListAsync();
    }

    public async Task<List<RolePermission>> GetRolePermissionsAsync(string roleName)
    {
        return await _context.RolePermissions
            .Where(x => x.RoleName == roleName)
            .ToListAsync();
    }

    public async Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted)
    {
        var existing = await _context.RolePermissions
            .FirstOrDefaultAsync(x => x.RoleName == roleName && x.PermissionKey == permissionKey);

        if (existing != null)
        {
            existing.IsGranted = isGranted;
        }
        else
        {
            _context.RolePermissions.Add(new RolePermission
            {
                RoleName = roleName,
                PermissionKey = permissionKey,
                IsGranted = isGranted
            });
        }

        await _context.SaveChangesAsync();
    }

    public async Task ResetRolePermissionsToDefaultsAsync(string roleName)
    {
        if (!string.Equals(roleName, "Manager", StringComparison.OrdinalIgnoreCase))
            return;

        var allPermissions = await _context.Permissions
            .Select(p => p.Key)
            .ToListAsync();

        var defaultGranted = GetManagerDefaultGranted();
        var existing = await _context.RolePermissions
            .Where(x => x.RoleName == roleName)
            .ToDictionaryAsync(x => x.PermissionKey);

        foreach (var permissionKey in allPermissions)
        {
            var isGranted = defaultGranted.Contains(permissionKey);

            if (existing.TryGetValue(permissionKey, out var rolePermission))
            {
                rolePermission.IsGranted = isGranted;
            }
            else
            {
                _context.RolePermissions.Add(new RolePermission
                {
                    RoleName = roleName,
                    PermissionKey = permissionKey,
                    IsGranted = isGranted
                });
            }
        }

        await _context.SaveChangesAsync();
    }

    public async Task SeedPermissionsAsync()
    {
        var existingKeys = await _context.Permissions
            .Select(p => p.Key)
            .ToListAsync();

        var allPermissions = GetAllPermissionDefinitions();

        // Excel Import modülü base projeden kaldırıldı. Eski DB'lerde kalmış izinleri temizle.
        var obsoletePermissionKeys = new[] { "excel.import" };
        var obsoletePermissions = await _context.Permissions
            .Where(p => obsoletePermissionKeys.Contains(p.Key))
            .ToListAsync();
        var obsoleteRolePermissions = await _context.RolePermissions
            .Where(rp => obsoletePermissionKeys.Contains(rp.PermissionKey))
            .ToListAsync();

        if (obsoletePermissions.Any() || obsoleteRolePermissions.Any())
        {
            _context.RolePermissions.RemoveRange(obsoleteRolePermissions);
            _context.Permissions.RemoveRange(obsoletePermissions);
            await _context.SaveChangesAsync();
        }

        var toAdd = allPermissions
            .Where(p => !existingKeys.Contains(p.Key))
            .ToList();

        if (toAdd.Any())
        {
            _context.Permissions.AddRange(toAdd);
            await _context.SaveChangesAsync();
        }

        // Manager için varsayılan kayıtları oluştur
        var existingRolePerms = await _context.RolePermissions
            .Where(x => x.RoleName == "Manager")
            .Select(x => x.PermissionKey)
            .ToListAsync();

        var defaultGranted = GetManagerDefaultGranted();
        var allKeys = allPermissions.Select(p => p.Key).ToList();

        var rolePermsToAdd = allKeys
            .Where(key => !existingRolePerms.Contains(key))
            .Select(key => new RolePermission
            {
                RoleName = "Manager",
                PermissionKey = key,
                IsGranted = defaultGranted.Contains(key)
            })
            .ToList();

        if (rolePermsToAdd.Any())
        {
            _context.RolePermissions.AddRange(rolePermsToAdd);
            await _context.SaveChangesAsync();
        }
    }

    private static List<string> GetManagerDefaultGranted() =>
    [
        "dashboard.view",
        "calendar.view",
        "reservations.view",
        "reservations.create",
        "reservations.edit",
        "expenses.view",
        "expenses.create",
        "expensecategories.view",
        "calendar.ical",
    ];

    private static List<Permission> GetAllPermissionDefinitions() =>
[
    // Dashboard
    new() { Key = "dashboard.view",    DisplayName = "Dashboard",                    Group = "Dashboard", SortOrder = 1 },
    new() { Key = "dashboard.finance", DisplayName = "Finansal Verileri Görüntüle", Group = "Dashboard", SortOrder = 2 },

    // Takvim Yönetimi (06.07.2026'da sidebar reorganizasyonuyla uyumlu hale getirildi)
    new() { Key = "calendar.view",         DisplayName = "Doluluk Takvimi",           Group = "Takvim Yönetimi", SortOrder = 1 },
    new() { Key = "calendar.ical",         DisplayName = "iCal Takvim Senkronizasyonu", Group = "Takvim Yönetimi", SortOrder = 2 },

    // Rezervasyon Yönetimi
    new() { Key = "reservations.view",     DisplayName = "Rezervasyonları Görüntüle", Group = "Rezervasyon Yönetimi", SortOrder = 1 },
    new() { Key = "reservations.create",   DisplayName = "Rezervasyon Oluştur",       Group = "Rezervasyon Yönetimi", SortOrder = 2 },
    // ⚠️ reservations.edit ayrıca "Onay Bekleyenler" ekranına erişimi de kontrol ediyor
    // (Acente menü grubunda görünür, ama tek bir izin anahtarı — burada tekrar listelenmiyor).
    new() { Key = "reservations.edit",     DisplayName = "Rezervasyon Düzenle / Onay Bekleyenler", Group = "Rezervasyon Yönetimi", SortOrder = 3 },
    new() { Key = "reservations.delete",   DisplayName = "Rezervasyon Sil",           Group = "Rezervasyon Yönetimi", SortOrder = 4 },

    // Oda Yönetimi
    new() { Key = "rooms.view",            DisplayName = "Oda Yönetimi Görüntüle",    Group = "Oda Yönetimi", SortOrder = 1 },
    // ⚠️ rooms.create koda RequirePermission olarak zaten yazılmıştı ama seed listesinde
    // hiç yoktu — yani Manager'a asla verilemiyordu (checkbox'ı bile yoktu). Eklendi.
    new() { Key = "rooms.create",          DisplayName = "Yeni Oda Ekle",             Group = "Oda Yönetimi", SortOrder = 2 },
    new() { Key = "rooms.edit",            DisplayName = "Oda Düzenle",               Group = "Oda Yönetimi", SortOrder = 3 },
    new() { Key = "pricing.view",          DisplayName = "Fiyatlandırma Görüntüle",   Group = "Oda Yönetimi", SortOrder = 4 },
    new() { Key = "pricing.edit",          DisplayName = "Fiyatlandırma Düzenle",     Group = "Oda Yönetimi", SortOrder = 5 },
    new() { Key = "features.view",         DisplayName = "Özellik Havuzu Görüntüle",  Group = "Oda Yönetimi", SortOrder = 6 },
    new() { Key = "features.edit",         DisplayName = "Özellik Havuzu Düzenle",    Group = "Oda Yönetimi", SortOrder = 7 },
    new() { Key = "extraservices.view",    DisplayName = "Ek Hizmetler Görüntüle",    Group = "Oda Yönetimi", SortOrder = 8 },
    new() { Key = "extraservices.edit",    DisplayName = "Ek Hizmetler Düzenle",      Group = "Oda Yönetimi", SortOrder = 9 },

    // Finans
    new() { Key = "expenses.view",         DisplayName = "Giderleri Görüntüle",       Group = "Finans", SortOrder = 1 },
    new() { Key = "expenses.create",       DisplayName = "Gider Ekle",                Group = "Finans", SortOrder = 2 },
    new() { Key = "expenses.edit",         DisplayName = "Gider Düzenle",             Group = "Finans", SortOrder = 3 },
    new() { Key = "expenses.delete",       DisplayName = "Gider Sil",                 Group = "Finans", SortOrder = 4 },
    new() { Key = "expensecategories.view",DisplayName = "Gider Kategorilerini Görüntüle", Group = "Finans", SortOrder = 5 },
    new() { Key = "expensecategories.edit",DisplayName = "Gider Kategorisi Düzenle",  Group = "Finans", SortOrder = 6 },
    new() { Key = "reports.view",          DisplayName = "Raporları Görüntüle",       Group = "Finans", SortOrder = 7 },
    new() { Key = "payments.refund",       DisplayName = "Ödeme İade / İptal",        Group = "Finans", SortOrder = 8 },

    // Dil & İçerik
    new() { Key = "languages.view",        DisplayName = "Dilleri Görüntüle",         Group = "Dil & İçerik", SortOrder = 1 },
    new() { Key = "languages.edit",        DisplayName = "Dil Düzenle",               Group = "Dil & İçerik", SortOrder = 2 },
    new() { Key = "translations.view",     DisplayName = "Çevirileri Görüntüle",      Group = "Dil & İçerik", SortOrder = 3 },
    new() { Key = "translations.edit",     DisplayName = "Çeviri Düzenle",            Group = "Dil & İçerik", SortOrder = 4 },
    new() { Key = "roomtranslations.view", DisplayName = "Oda Çevirilerini Görüntüle", Group = "Dil & İçerik", SortOrder = 5 },
    new() { Key = "roomtranslations.edit", DisplayName = "Oda Çevirisi Düzenle",    Group = "Dil & İçerik", SortOrder = 6 },
    new() { Key = "pages.view",            DisplayName = "İçerik Sayfalarını Görüntüle", Group = "Dil & İçerik", SortOrder = 7 },
    new() { Key = "pages.edit",            DisplayName = "İçerik Sayfası Düzenle",    Group = "Dil & İçerik", SortOrder = 8 },

    // Araçlar
    new() { Key = "settings.view",         DisplayName = "Site Ayarları Görüntüle",   Group = "Araçlar", SortOrder = 2 },
    new() { Key = "settings.edit",         DisplayName = "Site Ayarları Düzenle",     Group = "Araçlar", SortOrder = 3 },
    new() { Key = "logs.view",             DisplayName = "Sistem Logları",            Group = "Araçlar", SortOrder = 4 },
    new() { Key = "exchangerate.view",     DisplayName = "Döviz Kurları Görüntüle",   Group = "Araçlar", SortOrder = 5 },
    new() { Key = "exchangerate.edit",     DisplayName = "Döviz Kurları Güncelle",    Group = "Araçlar", SortOrder = 6 },
];
}
