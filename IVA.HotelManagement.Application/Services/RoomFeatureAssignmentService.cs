using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

/// <summary>Oda ↔ havuz atama yönetimi (RoomFeature bağ tablosu).</summary>
public class RoomFeatureAssignmentService : IRoomFeatureAssignmentService
{
    private readonly ApplicationDbContext _context;
    public RoomFeatureAssignmentService(ApplicationDbContext context) => _context = context;

    private static string PickName(IEnumerable<FeatureTranslation> trs, string lang)
    {
        var list = trs.ToList();
        string? Get(string l) => list.FirstOrDefault(t => t.LanguageCode == l)?.Name;
        return Get(lang) ?? Get("tr") ?? Get("en") ?? list.FirstOrDefault()?.Name ?? "";
    }

    public async Task<List<RoomFeatureAssignmentDto>> GetRoomAssignmentsAsync(int roomId, FeatureKind? kind = null, string? langCode = null)
    {
        var lang = string.IsNullOrWhiteSpace(langCode) ? "tr" : langCode!;

        var query = _context.RoomFeatures
            .Include(rf => rf.Feature).ThenInclude(f => f!.Translations)
            .Where(rf => rf.RoomId == roomId && rf.FeatureId != null);

        if (kind.HasValue) query = query.Where(rf => rf.Feature!.Kind == kind.Value);

        var links = await query.OrderBy(rf => rf.SortOrder).ToListAsync();

        return links.Select(rf => new RoomFeatureAssignmentDto
        {
            RoomFeatureId = rf.Id,
            FeatureId = rf.FeatureId!.Value,
            IconClass = rf.Feature!.IconClass,
            Kind = rf.Feature.Kind,
            Name = PickName(rf.Feature.Translations, lang),
            Quantity = rf.Quantity,
            SortOrder = rf.SortOrder
        }).ToList();
    }

    public async Task<List<FeatureCatalogDto>> GetAvailableFeaturesAsync(int roomId, FeatureKind kind)
    {
        var assignedIds = await _context.RoomFeatures
            .Where(rf => rf.RoomId == roomId && rf.FeatureId != null)
            .Select(rf => rf.FeatureId!.Value)
            .ToListAsync();

        var features = await _context.Features
            .Include(f => f.Translations)
            .Where(f => f.Kind == kind && f.IsActive && !assignedIds.Contains(f.Id))
            .ToListAsync();

        return features
            .OrderBy(f => PickName(f.Translations, "tr"))
            .Select(f => new FeatureCatalogDto
            {
                Id = f.Id,
                IconClass = f.IconClass,
                Kind = f.Kind,
                IsActive = f.IsActive,
                NameTr = f.Translations.FirstOrDefault(t => t.LanguageCode == "tr")?.Name ?? "",
                NameEn = f.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? "",
                NameAr = f.Translations.FirstOrDefault(t => t.LanguageCode == "ar")?.Name ?? ""
            }).ToList();
    }

    public async Task<int> AssignAsync(int roomId, int featureId, int quantity = 1)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var existing = await _context.RoomFeatures
            .FirstOrDefaultAsync(rf => rf.RoomId == roomId && rf.FeatureId == featureId);
        if (existing is not null) return existing.Id; // zaten atanmış

        var maxOrder = await _context.RoomFeatures
            .Where(rf => rf.RoomId == roomId)
            .MaxAsync(rf => (int?)rf.SortOrder) ?? 0;

        var link = new RoomFeature
        {
            RoomId = roomId,
            FeatureId = featureId,
            Quantity = quantity < 1 ? 1 : quantity,
            SortOrder = maxOrder + 1
        };
        _context.RoomFeatures.Add(link);
        await _context.SaveChangesAsync();
        return link.Id;
    }

    public async Task AssignManyAsync(int roomId, IEnumerable<int> featureIds)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var ids = featureIds.Distinct().ToList();
        if (!ids.Any()) return;

        var already = await _context.RoomFeatures
            .Where(rf => rf.RoomId == roomId && rf.FeatureId != null && ids.Contains(rf.FeatureId!.Value))
            .Select(rf => rf.FeatureId!.Value)
            .ToListAsync();

        var toAdd = ids.Except(already).ToList();
        if (!toAdd.Any()) return;

        var maxOrder = await _context.RoomFeatures
            .Where(rf => rf.RoomId == roomId)
            .MaxAsync(rf => (int?)rf.SortOrder) ?? 0;

        foreach (var fid in toAdd)
            _context.RoomFeatures.Add(new RoomFeature
            {
                RoomId = roomId,
                FeatureId = fid,
                Quantity = 1,
                SortOrder = ++maxOrder
            });

        await _context.SaveChangesAsync();
    }

    public async Task UpdateQuantityAsync(int roomFeatureId, int quantity)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var link = await _context.RoomFeatures.FindAsync(roomFeatureId);
        if (link is null) return;
        link.Quantity = quantity < 1 ? 1 : quantity;
        await _context.SaveChangesAsync();
    }

    public async Task UnassignAsync(int roomFeatureId)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var link = await _context.RoomFeatures.FindAsync(roomFeatureId);
        if (link is null) return;
        _context.RoomFeatures.Remove(link);
        await _context.SaveChangesAsync();
    }

    public async Task ReorderAsync(List<int> orderedRoomFeatureIds)
    {
        await using var gate = await RoomMutationGate.AcquireAsync(_context);
        var links = await _context.RoomFeatures
            .Where(rf => orderedRoomFeatureIds.Contains(rf.Id))
            .ToListAsync();

        for (int i = 0; i < orderedRoomFeatureIds.Count; i++)
        {
            var link = links.FirstOrDefault(l => l.Id == orderedRoomFeatureIds[i]);
            if (link is not null) link.SortOrder = i + 1;
        }
        await _context.SaveChangesAsync();
    }
}