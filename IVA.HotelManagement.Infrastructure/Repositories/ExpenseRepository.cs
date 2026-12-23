using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Infrastructure.Repositories;

public class ExpenseRepository : IExpenseRepository
{
    private readonly ApplicationDbContext _context;

    public ExpenseRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<(List<Expense> Items, int TotalCount)> GetFilteredAsync(ExpenseFilterDto filter)
    {
        var query = _context.Expenses
            .Include(e => e.Category)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(filter.SearchTerm))
        {
            var term = filter.SearchTerm.ToLower();
            query = query.Where(e => e.Description.ToLower().Contains(term));
        }

        if (filter.ExpenseCategoryId.HasValue)
            query = query.Where(e => e.ExpenseCategoryId == filter.ExpenseCategoryId.Value);

        if (filter.DateFrom.HasValue)
            query = query.Where(e => e.Date >= filter.DateFrom.Value);

        if (filter.DateTo.HasValue)
            query = query.Where(e => e.Date <= filter.DateTo.Value);

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(e => e.Date)
            .ThenByDescending(e => e.CreatedAt)
            .Skip((filter.Page - 1) * filter.PageSize)
            .Take(filter.PageSize)
            .ToListAsync();

        return (items, totalCount);
    }

    public async Task<Expense?> GetByIdAsync(int id)
    {
        return await _context.Expenses
            .Include(e => e.Category)
            .FirstOrDefaultAsync(e => e.Id == id);
    }

    public async Task<Expense> CreateAsync(Expense expense)
    {
        await _context.Expenses.AddAsync(expense);
        await _context.SaveChangesAsync();
        return expense;
    }

    public async Task UpdateAsync(Expense expense)
    {
        _context.Expenses.Update(expense);
        await _context.SaveChangesAsync();
    }

    public async Task DeleteAsync(Expense expense)
    {
        _context.Expenses.Remove(expense);
        await _context.SaveChangesAsync();
    }

    public async Task<decimal> GetTotalAsync()
    {
        return await _context.Expenses.SumAsync(e => e.Amount);
    }
}
