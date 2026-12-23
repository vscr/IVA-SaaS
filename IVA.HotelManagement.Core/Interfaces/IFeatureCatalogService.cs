using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IFeatureCatalogService
{
    Task<List<FeatureCatalogDto>> GetAllAsync(FeatureKind? kind = null);
    Task<Feature?> GetByIdAsync(int id);
    Task<int> CreateAsync(FeatureKind kind, string iconClass, Dictionary<string, string> translations);
    Task UpdateAsync(int id, string iconClass, bool isActive, Dictionary<string, string> translations);
    Task<(bool Success, string? Error)> DeleteAsync(int id);
}