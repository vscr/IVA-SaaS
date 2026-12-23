using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class Expense : BaseEntity
{
    public DateTime Date { get; set; }

    [Range(0, double.MaxValue)]
    public decimal Amount { get; set; }

    [Required]
    [MaxLength(500)]
    public string Description { get; set; } = string.Empty;

    public int ExpenseCategoryId { get; set; }

    public ExpenseCategory Category { get; set; } = null!;

    [MaxLength(100)]
    public string? CreatedBy { get; set; }
}
