using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>
/// Heritage tanım listeleri: rezervasyon kaynağı ve ödeme yöntemi (panelden yönetilir). Okumalar otel önbelleğinde;
/// her yazma önbelleği temizler.
/// </summary>
public interface ILookupService
{
    /// <summary>Tanımlar, sıralı. Tabloda olmayan korumalı kayıtlar varsayılan adlarıyla eklenir (Id 0).</summary>
    Task<IReadOnlyList<LookupItem>> GetAsync(LookupKind kind, bool activeOnly = false);

    /// <summary>Kod → ad çözücü (listeleri döngüde çevirmek için).</summary>
    Task<LookupNames> GetNamesAsync(LookupKind kind);

    /// <summary>Kod geçerli mi (tanımlı; activeOnly ise aktif)?</summary>
    Task<bool> ExistsAsync(LookupKind kind, string? code, bool activeOnly = true);

    Task<(bool Success, string? Error, LookupItem? Item)> CreateAsync(LookupKind kind, string name);
    Task<(bool Success, string? Error)> UpdateAsync(int id, string name, bool isActive, int sortOrder);
    Task<(bool Success, string? Error)> DeleteAsync(int id);

    /// <summary>Kodu kullanan kayıt sayısı (rezervasyon; ödeme yönteminde tahsilat satırları da).</summary>
    Task<Dictionary<string, int>> UsageAsync(LookupKind kind);
}

/// <summary>Kod → ad. Bilinmeyen kod olduğu gibi döner; boş kod "—".</summary>
public sealed class LookupNames
{
    private readonly Dictionary<string, LookupItem> _items;

    public LookupNames(IEnumerable<LookupItem> items) =>
        _items = items.GroupBy(i => i.Code).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    /// <summary>Tanım listesi okunamayan yerler için (servis yoksa): varsayılan Türkçe adlar.</summary>
    public static LookupNames Defaults(LookupKind kind) => new(LookupCodes.System.Where(d => d.Kind == kind)
        .Select(d => new LookupItem { Kind = kind, Code = d.Code, NameTr = d.NameTr, IsSystem = d.Protected, SortOrder = d.SortOrder }));

    public string this[string? code] => Name(code);

    public string Name(string? code) =>
        string.IsNullOrEmpty(code) ? "—" : _items.TryGetValue(code, out var item) ? item.NameTr : code;

    /// <summary>Kod tanımlı mı (silinmiş tanımın kodu false döner).</summary>
    public bool Has(string? code) => code != null && _items.ContainsKey(code);
}
