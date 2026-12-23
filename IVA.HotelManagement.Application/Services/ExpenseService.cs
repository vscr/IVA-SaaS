using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class ExpenseService : IExpenseService
{
    private readonly IExpenseRepository _expenseRepository;
    private readonly ApplicationDbContext _context;

    public ExpenseService(IExpenseRepository expenseRepository, ApplicationDbContext context)
    {
        _expenseRepository = expenseRepository;
        _context = context;
    }

    public async Task<PagedResult<ExpenseListDto>> GetFilteredAsync(ExpenseFilterDto filter)
    {
        var (items, totalCount) = await _expenseRepository.GetFilteredAsync(filter);

        return new PagedResult<ExpenseListDto>
        {
            Items = items.Select(e => new ExpenseListDto
            {
                Id = e.Id,
                Date = e.Date,
                Amount = e.Amount,
                Description = e.Description,
                ExpenseCategoryId = e.ExpenseCategoryId,
                Category = e.Category?.Name ?? "Diğer",
                CategoryRaw = e.ExpenseCategoryId.ToString(),
                CreatedBy = e.CreatedBy,
                CreatedAt = e.CreatedAt
            }).ToList(),
            TotalCount = totalCount,
            Page = filter.Page,
            PageSize = filter.PageSize
        };
    }

    public async Task<ExpenseCreateDto?> GetForEditAsync(int id)
    {
        var expense = await _expenseRepository.GetByIdAsync(id);
        if (expense == null) return null;

        return new ExpenseCreateDto
        {
            Id = expense.Id,
            Date = expense.Date,
            Amount = expense.Amount,
            Description = expense.Description,
            ExpenseCategoryId = expense.ExpenseCategoryId
        };
    }

    public async Task<(bool Success, string? Error)> CreateAsync(ExpenseCreateDto dto, string? userName)
    {
        var categoryExists = await _context.ExpenseCategories.AnyAsync(c => c.Id == dto.ExpenseCategoryId && c.IsActive);
        if (!categoryExists)
            return (false, "Geçerli bir gider kategorisi seçmelisiniz.");

        var expense = new Expense
        {
            Date = dto.Date,
            Amount = dto.Amount,
            Description = dto.Description,
            ExpenseCategoryId = dto.ExpenseCategoryId,
            CreatedBy = userName
        };

        await _expenseRepository.CreateAsync(expense);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(ExpenseCreateDto dto)
    {
        if (!dto.Id.HasValue)
            return (false, "Gider ID bulunamadı.");

        var expense = await _expenseRepository.GetByIdAsync(dto.Id.Value);
        if (expense == null)
            return (false, "Gider kaydı bulunamadı.");

        // Giderin mevcut kategorisi sonradan pasife alındıysa korunabilir; yeni seçim olarak yalnız aktif kategori geçer.
        var current = expense.ExpenseCategoryId;
        var categoryExists = await _context.ExpenseCategories
            .AnyAsync(c => c.Id == dto.ExpenseCategoryId && (c.IsActive || c.Id == current));
        if (!categoryExists)
            return (false, "Geçerli bir gider kategorisi seçmelisiniz.");

        expense.Date = dto.Date;
        expense.Amount = dto.Amount;
        expense.Description = dto.Description;
        expense.ExpenseCategoryId = dto.ExpenseCategoryId;

        await _expenseRepository.UpdateAsync(expense);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteAsync(int id)
    {
        var expense = await _expenseRepository.GetByIdAsync(id);
        if (expense == null)
            return (false, "Gider kaydı bulunamadı.");

        await _expenseRepository.DeleteAsync(expense);
        return (true, null);
    }
}
