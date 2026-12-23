using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IExpenseCategoryService
{
    Task<List<ExpenseCategoryManageDto>> GetAllAsync(bool includeInactive = true);
    Task<List<ExpenseCategoryManageDto>> GetActiveAsync();
    Task<ExpenseCategoryManageDto?> GetByIdAsync(int id);
    Task<(bool Success, string? Error)> CreateAsync(ExpenseCategoryManageDto dto);
    /// <summary>Adla yeni aktif kategori, listenin sonuna (Tanım Listeleri ve gider formundaki hızlı ekleme).</summary>
    Task<(ExpenseCategoryManageDto? Category, string? Error)> AddAsync(string? name);
    Task<(bool Success, string? Error)> UpdateAsync(ExpenseCategoryManageDto dto);
    Task<(bool Success, string? Error)> DeleteAsync(int id);
}
