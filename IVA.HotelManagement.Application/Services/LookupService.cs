using System.Globalization;
using System.Text;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Application.Services;

/// <summary>
/// Heritage tanım listeleri (27.09.2026): rezervasyon kaynağı / ödeme yöntemi (eskiden enum). Okumalar 10 dk önbellekte;
/// her yazma önbelleği temizler. Tabloda olmayan KORUMALI kayıt (tohum henüz çalışmadıysa, testler) varsayılan adıyla
/// listeye eklenir. Silinebilir varsayılanlar (OTA'lar …) eklenmez: panelden silindiyse silinmiş kalır. Yalnız Türkçe ad.
/// SaaS: kayıtlar otele ait (DbContext tenant filtresi); önbellek anahtarı otel kimliğini içerir. Önbellek verilmezse
/// (testler, servis içi yedek) her çağrı veritabanını okur.
/// </summary>
public class LookupService : ILookupService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private readonly ApplicationDbContext _context;
    private readonly IMemoryCache? _cache;

    public LookupService(ApplicationDbContext context, IMemoryCache? cache = null)
    {
        _context = context;
        _cache = cache;
    }

    private string CacheKey(LookupKind kind) => $"lookup_items_{_context.CurrentTenantId:N}_{(int)kind}";

    private void Invalidate(LookupKind kind) => _cache?.Remove(CacheKey(kind));

    public async Task<IReadOnlyList<LookupItem>> GetAsync(LookupKind kind, bool activeOnly = false)
    {
        IReadOnlyList<LookupItem> all;
        if (_cache == null) all = await LoadAsync(kind);
        else
            all = await _cache.GetOrCreateAsync(CacheKey(kind), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheTtl;
                return LoadAsync(kind);
            }) ?? Array.Empty<LookupItem>();

        return activeOnly ? all.Where(x => x.IsActive).ToList() : all;
    }

    private async Task<IReadOnlyList<LookupItem>> LoadAsync(LookupKind kind)
    {
        var rows = await _context.LookupItems.AsNoTracking().Where(x => x.Kind == kind).ToListAsync();
        var codes = rows.Select(r => r.Code).ToHashSet(StringComparer.Ordinal);
        rows.AddRange(LookupCodes.System
            .Where(d => d.Kind == kind && d.Protected && !codes.Contains(d.Code))
            .Select(d => new LookupItem
            {
                Kind = d.Kind, Code = d.Code, NameTr = d.NameTr,
                IsSystem = true, IsActive = true, SortOrder = d.SortOrder
            }));
        return rows
            .OrderBy(r => r.SortOrder)
            .ThenBy(r => r.NameTr, StringComparer.Create(Tr, true))
            .ToList();
    }

    public async Task<LookupNames> GetNamesAsync(LookupKind kind) => new(await GetAsync(kind));

    public async Task<bool> ExistsAsync(LookupKind kind, string? code, bool activeOnly = true) =>
        !string.IsNullOrEmpty(code) && (await GetAsync(kind, activeOnly)).Any(x => x.Code == code);

    public async Task<(bool Success, string? Error, LookupItem? Item)> CreateAsync(LookupKind kind, string name)
    {
        if (!Enum.IsDefined(kind)) return (false, "Geçersiz liste.", null);
        var (tr, error) = CleanName(name);
        if (error != null) return (false, error, null);

        var existing = await GetAsync(kind);
        if (existing.Any(x => SameName(x.NameTr, tr)))
            return (false, $"\"{tr}\" adıyla bir kayıt zaten var.", null);

        var item = new LookupItem
        {
            Kind = kind,
            Code = UniqueCode(tr, existing.Select(x => x.Code)),
            NameTr = tr,
            IsSystem = false,
            IsActive = true,
            // "Diğer" (1000) en sonda kalsın: yeniler ondan önce
            SortOrder = existing.Where(x => x.SortOrder < 1000).Select(x => x.SortOrder).DefaultIfEmpty(0).Max() + 10
        };
        _context.LookupItems.Add(item);
        await _context.SaveChangesAsync();
        Invalidate(kind);
        return (true, null, item);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(int id, string name, bool isActive, int sortOrder)
    {
        var item = await _context.LookupItems.FirstOrDefaultAsync(x => x.Id == id);
        if (item == null) return (false, "Kayıt bulunamadı.");

        var (tr, error) = CleanName(name);
        if (error != null) return (false, error);

        if ((await GetAsync(item.Kind)).Any(x => x.Id != id && SameName(x.NameTr, tr)))
            return (false, $"\"{tr}\" adıyla başka bir kayıt var.");

        // Korumalı kaydı yazılım kullanır (misafir, acente, online ödeme …): pasife alınamaz.
        if (item.IsSystem && !isActive)
            return (false, "Sistem kaydı pasife alınamaz; yalnız adı ve sırası değiştirilebilir.");

        item.NameTr = tr;
        item.IsActive = isActive;
        item.SortOrder = Math.Clamp(sortOrder, 0, 9999);
        item.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        Invalidate(item.Kind);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var item = await _context.LookupItems.FirstOrDefaultAsync(x => x.Id == id);
        if (item == null) return (false, "Kayıt bulunamadı.");
        if (item.IsSystem) return (false, "Sistem kaydı silinemez.");

        var used = (await UsageAsync(item.Kind)).GetValueOrDefault(item.Code);
        if (used > 0)
            return (false, $"\"{item.NameTr}\" {used} kayıtta kullanılıyor; silinemez. Listede görünmesin istiyorsanız pasife alın.");

        _context.LookupItems.Remove(item);
        await _context.SaveChangesAsync();
        Invalidate(item.Kind);
        return (true, null);
    }

    public async Task<Dictionary<string, int>> UsageAsync(LookupKind kind)
    {
        switch (kind)
        {
            case LookupKind.ReservationSource:
                return await _context.Reservations.GroupBy(r => r.Source)
                    .Select(g => new { Code = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Code, x => x.Count);
            case LookupKind.PaymentMethod:
                // SaaS: tahsilat satırları da yöntemi tutar (Kasa raporu adını gösterir); onlar da kullanım sayılır.
                var reservations = await _context.Reservations.GroupBy(r => r.PaymentMethod)
                    .Select(g => new { Code = g.Key, Count = g.Count() }).ToListAsync();
                var entries = await _context.PaymentEntries.GroupBy(e => e.Method)
                    .Select(g => new { Code = g.Key, Count = g.Count() }).ToListAsync();
                return reservations.Concat(entries).GroupBy(x => x.Code)
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    // Türkçe-güvenli büyük/küçük harf eşitliği: "Instagram" ile "instagram" (I → ı) aynı sayılır. İ/I/ı/i → i.
    private static readonly CultureInfo Tr = new("tr-TR");
    private static string Fold(string s) => s.Trim().ToLower(Tr).Replace('ı', 'i');
    internal static bool SameName(string a, string b) => Fold(a) == Fold(b);

    private static (string Name, string? Error) CleanName(string? name)
    {
        var t = name?.Trim();
        if (string.IsNullOrEmpty(t)) return ("", "Ad zorunludur.");
        if (t.Length > LookupCodes.NameMaxLength) return ("", $"Ad en fazla {LookupCodes.NameMaxLength} karakter olabilir.");
        return (t, null);
    }

    /// <summary>
    /// Kayıtlarda saklanacak kalıcı kod: Türkçe addan ASCII (ör. "Instagram Reklamı" → "InstagramReklami"),
    /// en çok 20 karakter; çakışırsa sonuna sayı eklenir. Ad sonradan değişse de kod değişmez.
    /// </summary>
    public static string UniqueCode(string name, IEnumerable<string> taken)
    {
        var map = new Dictionary<char, string> { ['ı'] = "i", ['İ'] = "I", ['ş'] = "s", ['Ş'] = "S", ['ğ'] = "g", ['Ğ'] = "G", ['ü'] = "u", ['Ü'] = "U", ['ö'] = "o", ['Ö'] = "O", ['ç'] = "c", ['Ç'] = "C" };
        var sb = new StringBuilder();
        var upperNext = true;
        foreach (var ch in name.Normalize(NormalizationForm.FormC))
        {
            var s = map.TryGetValue(ch, out var r) ? r : ch.ToString();
            foreach (var c in s.Normalize(NormalizationForm.FormD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
                if (c < 128 && char.IsLetterOrDigit(c))
                {
                    sb.Append(upperNext ? char.ToUpperInvariant(c) : c);
                    upperNext = false;
                }
                else upperNext = true;
            }
        }

        var baseCode = sb.Length == 0 ? "Kayit" : sb.ToString();
        if (char.IsDigit(baseCode[0])) baseCode = "K" + baseCode;
        var takenSet = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);

        string Fit(string code, string suffix) =>
            (code.Length + suffix.Length > LookupCodes.CodeMaxLength ? code[..(LookupCodes.CodeMaxLength - suffix.Length)] : code) + suffix;

        var candidate = Fit(baseCode, "");
        for (var i = 2; takenSet.Contains(candidate); i++)
            candidate = Fit(baseCode, i.ToString());
        return candidate;
    }
}
