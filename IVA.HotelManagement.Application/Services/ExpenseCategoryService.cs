using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class ExpenseCategoryService : IExpenseCategoryService
{
    private readonly ApplicationDbContext _context;

    public ExpenseCategoryService(ApplicationDbContext context)
    {
        _context = context;
    }

    private static readonly System.Globalization.CultureInfo Turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>
    /// Aynı adlı kategori ("yakıt" ile "Yakıt" aynı sayılır, Türkçe İ/ı kuralıyla). Otelin kategori listesi küçüktür;
    /// karşılaştırma veritabanı yerel ayarına bağlı kalmasın diye bellekte yapılır.
    /// </summary>
    private async Task<ExpenseCategory?> FindSameNameAsync(string name, int? exceptId = null)
    {
        var all = await _context.ExpenseCategories.AsNoTracking().ToListAsync();
        return all.FirstOrDefault(c => c.Id != exceptId
            && string.Compare(c.Name.Trim(), name, Turkish, System.Globalization.CompareOptions.IgnoreCase) == 0);
    }

    public async Task<List<ExpenseCategoryManageDto>> GetAllAsync(bool includeInactive = true)
    {
        var query = _context.ExpenseCategories.AsQueryable();
        if (!includeInactive)
            query = query.Where(c => c.IsActive);

        return await query
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.Name)
            .Select(c => new ExpenseCategoryManageDto
            {
                Id = c.Id,
                Name = c.Name,
                SortOrder = c.SortOrder,
                IsActive = c.IsActive,
                ExpenseCount = c.Expenses.Count
            })
            .ToListAsync();
    }

    public Task<List<ExpenseCategoryManageDto>> GetActiveAsync() => GetAllAsync(includeInactive: false);

    public async Task<ExpenseCategoryManageDto?> GetByIdAsync(int id)
    {
        return await _context.ExpenseCategories
            .Where(c => c.Id == id)
            .Select(c => new ExpenseCategoryManageDto
            {
                Id = c.Id,
                Name = c.Name,
                SortOrder = c.SortOrder,
                IsActive = c.IsActive,
                ExpenseCount = c.Expenses.Count
            })
            .FirstOrDefaultAsync();
    }

    public async Task<(bool Success, string? Error)> CreateAsync(ExpenseCategoryManageDto dto)
    {
        var name = dto.Name.Trim();
        var exists = await FindSameNameAsync(name) != null;
        if (exists) return (false, "Bu isimde bir gider kategorisi zaten var.");

        _context.ExpenseCategories.Add(new ExpenseCategory
        {
            Name = name,
            SortOrder = dto.SortOrder,
            IsActive = dto.IsActive
        });

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public const int NameMaxLength = 100;

    public async Task<(ExpenseCategoryManageDto? Category, string? Error)> AddAsync(string? name)
    {
        var clean = name?.Trim();
        if (string.IsNullOrEmpty(clean)) return (null, "Kategori adı zorunludur.");
        if (clean.Length > NameMaxLength) return (null, $"Kategori adı en fazla {NameMaxLength} karakter olabilir.");

        // Aynı ad kuralı CreateAsync ile aynı (Türkçe büyük/küçük harf duyarsız); pasif kayıt formda görünmediği için ayrıca söylenir.
        var same = await FindSameNameAsync(clean);
        if (same != null)
            return (null, same.IsActive
                ? "Bu isimde bir gider kategorisi zaten var."
                : "Bu isimde pasif bir gider kategorisi var. Tanım Listeleri → Gider Kategorileri'nden aktif edebilirsiniz.");

        // Heritage: yeniler sona eklenir.
        var sortOrder = (await _context.ExpenseCategories.MaxAsync(c => (int?)c.SortOrder) ?? 0) + 10;
        var category = new ExpenseCategory { Name = clean, SortOrder = sortOrder, IsActive = true };
        _context.ExpenseCategories.Add(category);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Aynı anda aynı ad (otel içinde tekil indeks).
            _context.Entry(category).State = EntityState.Detached;
            return (null, "Bu isimde bir gider kategorisi zaten var.");
        }

        return (new ExpenseCategoryManageDto { Id = category.Id, Name = category.Name, SortOrder = sortOrder, IsActive = true }, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(ExpenseCategoryManageDto dto)
    {
        var category = await _context.ExpenseCategories.FindAsync(dto.Id);
        if (category == null) return (false, "Gider kategorisi bulunamadı.");

        var name = dto.Name.Trim();
        var exists = await FindSameNameAsync(name, exceptId: dto.Id) != null;
        if (exists) return (false, "Bu isimde başka bir gider kategorisi zaten var.");

        category.Name = name;
        category.SortOrder = dto.SortOrder;
        category.IsActive = dto.IsActive;
        category.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var category = await _context.ExpenseCategories
            .Include(c => c.Expenses)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (category == null) return (false, "Gider kategorisi bulunamadı.");
        if (category.Expenses.Any())
            return (false, "Bu kategoriye bağlı gider kayıtları olduğu için silinemez. İsterseniz pasif hale getirin.");

        _context.ExpenseCategories.Remove(category);
        await _context.SaveChangesAsync();
        return (true, null);
    }
}
