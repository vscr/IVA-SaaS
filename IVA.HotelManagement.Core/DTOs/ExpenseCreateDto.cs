using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class ExpenseCreateDto
{
    public int? Id { get; set; }

    [Required(ErrorMessage = "Tarih zorunludur.")]
    [Display(Name = "Tarih")]
    [DataType(DataType.Date)]
    public DateTime Date { get; set; } = DateTime.Today;

    [Required(ErrorMessage = "Tutar zorunludur.")]
    [Range(0.01, double.MaxValue, ErrorMessage = "Tutar sıfırdan büyük olmalıdır.")]
    [Display(Name = "Tutar (₺)")]
    public decimal Amount { get; set; }

    [Required(ErrorMessage = "Açıklama zorunludur.")]
    [MaxLength(500, ErrorMessage = "Açıklama en fazla 500 karakter olabilir.")]
    [Display(Name = "Açıklama")]
    public string Description { get; set; } = string.Empty;

    [Required(ErrorMessage = "Kategori zorunludur.")]
    [Display(Name = "Kategori")]
    public int ExpenseCategoryId { get; set; }
}
