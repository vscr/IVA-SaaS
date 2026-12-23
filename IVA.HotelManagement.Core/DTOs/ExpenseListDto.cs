namespace IVA.HotelManagement.Core.DTOs;

public class ExpenseListDto
{
    public int Id { get; set; }
    public DateTime Date { get; set; }
    public decimal Amount { get; set; }
    public string Description { get; set; } = string.Empty;
    public int ExpenseCategoryId { get; set; }
    public string Category { get; set; } = string.Empty;
    public string CategoryRaw { get; set; } = string.Empty;
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}
