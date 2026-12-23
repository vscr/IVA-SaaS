using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IExpenseRepository
{
    Task<(List<Expense> Items, int TotalCount)> GetFilteredAsync(ExpenseFilterDto filter);
    Task<Expense?> GetByIdAsync(int id);
    Task<Expense> CreateAsync(Expense expense);
    Task UpdateAsync(Expense expense);
    Task DeleteAsync(Expense expense);
    Task<decimal> GetTotalAsync();
}