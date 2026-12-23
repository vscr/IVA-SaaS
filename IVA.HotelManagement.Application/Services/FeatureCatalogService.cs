using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Ortak havuz (katalog) CRUD — Feature + FeatureTranslation yönetimi.</summary>
public class FeatureCatalogService : IFeatureCatalogService
{
    private readonly ApplicationDbContext _context;
    public FeatureCatalogService(ApplicationDbContext context) => _context = context;

    private static string PickName(IEnumerable<FeatureTranslation> trs, string lang)
    {
        var list = trs.ToList();
        string? Get(string l) => list.FirstOrDefault(t => t.LanguageCode == l)?.Name;
        return Get(lang) ?? Get("tr") ?? Get("en") ?? list.FirstOrDefault()?.Name ?? "";
    }

    public async Task<List<FeatureCatalogDto>> GetAllAsync(FeatureKind? kind = null)
    {
        var query = _context.Features.Include(f => f.Translations).AsQueryable();
        if (kind.HasValue) query = query.Where(f => f.Kind == kind.Value);

        var features = await query.ToListAsync();

        // Kullanım sayısı (kaç odada atanmış)
        var usage = await _context.RoomFeatures
            .Where(rf => rf.FeatureId != null)
            .GroupBy(rf => rf.FeatureId!.Value)
            .Select(g => new { FeatureId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.FeatureId, x => x.Count);

        return features
            .OrderBy(f => f.Kind)
            .ThenBy(f => PickName(f.Translations, "tr"))
            .Select(f => new FeatureCatalogDto
            {
                Id = f.Id,
                IconClass = f.IconClass,
                Kind = f.Kind,
                IsActive = f.IsActive,
                NameTr = f.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name ?? "",
                NameEn = f.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? "",
                NameAr = f.Translations.FirstOrDefault(t => t.LanguageCode == "ar")?.Name ?? "",
                UsageCount = usage.GetValueOrDefault(f.Id, 0)
            })
            .ToList();
    }

    public async Task<Feature?> GetByIdAsync(int id) =>
        await _context.Features.Include(f => f.Translations).FirstOrDefaultAsync(f => f.Id == id);

    public async Task<int> CreateAsync(FeatureKind kind, string iconClass, Dictionary<string, string> translations)
    {
        var feature = new Feature
        {
            IconClass = (iconClass ?? "").Trim(),
            Kind = kind,
            IsActive = true,
            Translations = translations
                .Where(t => !string.IsNullOrWhiteSpace(t.Value))
                .Select(t => new FeatureTranslation { LanguageCode = t.Key, Name = t.Value.Trim() })
                .ToList()
        };
        _context.Features.Add(feature);
        await _context.SaveChangesAsync();
        return feature.Id;
    }

    public async Task UpdateAsync(int id, string iconClass, bool isActive, Dictionary<string, string> translations)
    {
        var feature = await _context.Features.Include(f => f.Translations).FirstOrDefaultAsync(f => f.Id == id);
        if (feature is null) return;

        feature.IconClass = (iconClass ?? "").Trim();
        feature.IsActive = isActive;

        foreach (var (lang, value) in translations)
        {
            var tr = feature.Translations.FirstOrDefault(t => t.LanguageCode == lang);
            if (tr is not null)
                tr.Name = (value ?? "").Trim();
            else if (!string.IsNullOrWhiteSpace(value))
                feature.Translations.Add(new FeatureTranslation
                {
                    FeatureId = feature.Id,
                    LanguageCode = lang,
                    Name = value.Trim()
                });
        }
        await _context.SaveChangesAsync();
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var feature = await _context.Features.FirstOrDefaultAsync(f => f.Id == id);
        if (feature is null) return (false, "Özellik bulunamadı.");

        // FK Restrict olduğu için önce bağ satırlarını elle temizle
        var links = await _context.RoomFeatures.Where(rf => rf.FeatureId == id).ToListAsync();
        if (links.Any()) _context.RoomFeatures.RemoveRange(links);

        _context.Features.Remove(feature); // FeatureTranslation cascade ile gider
        await _context.SaveChangesAsync();
        return (true, null);
    }
}