using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IExpenseService
{
    Task<PagedResult<ExpenseListDto>> GetFilteredAsync(ExpenseFilterDto filter);
    Task<ExpenseCreateDto?> GetForEditAsync(int id);
    Task<(bool Success, string? Error)> CreateAsync(ExpenseCreateDto dto, string? userName);
    Task<(bool Success, string? Error)> UpdateAsync(ExpenseCreateDto dto);
    Task<(bool Success, string? Error)> DeleteAsync(int id);
}