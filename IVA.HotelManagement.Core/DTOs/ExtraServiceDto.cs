using IVA.HotelManagement.Core.Enums;

using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.DTOs;

public class ExtraServiceDto : IValidatableObject
{
    public int Id { get; set; }

    // Default / fallback alanlar
    [StringLength(100, ErrorMessage = "Ek hizmet adı en fazla 100 karakter olabilir.")]
    public string? Name { get; set; } = string.Empty;
    [StringLength(500, ErrorMessage = "Açıklama en fazla 500 karakter olabilir.")]
    public string? Description { get; set; }

    public ExtraServicePricingType PricingType { get; set; }
    public bool IsActive { get; set; }
    public int SortOrder { get; set; }
    [StringLength(100, ErrorMessage = "İkon sınıfı en fazla 100 karakter olabilir.")]
    public string? IconClass { get; set; }

    public List<ExtraServiceTranslationDto> Translations { get; set; } = new();

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var tr = Translations.FirstOrDefault(t => string.Equals(t.LanguageCode, "tr", StringComparison.OrdinalIgnoreCase));
        var name = string.IsNullOrWhiteSpace(tr?.Name) ? Name : tr.Name;
        if (string.IsNullOrWhiteSpace(name))
            yield return new ValidationResult("Türkçe ek hizmet adı zorunludur.");
        else if (name.Trim().Length > 100)
            yield return new ValidationResult("Türkçe ek hizmet adı en fazla 100 karakter olabilir.");
        if (!Enum.IsDefined(PricingType))
            yield return new ValidationResult("Geçerli bir fiyat tipi seçin.", [nameof(PricingType)]);
        if (SortOrder < 0)
            yield return new ValidationResult("Sıra sıfır veya pozitif olmalıdır.", [nameof(SortOrder)]);
        if (Translations.Any(t => t.LanguageCode is not ("tr" or "en" or "ar")) ||
            Translations.GroupBy(t => t.LanguageCode, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
            yield return new ValidationResult("Çeviri dilleri geçersiz veya tekrarlı.");
    }
}

public class ExtraServiceTranslationDto : IValidatableObject
{
    public string LanguageCode { get; set; } = string.Empty;
    [StringLength(200, ErrorMessage = "Çeviri adı en fazla 200 karakter olabilir.")]
    public string? Name { get; set; } = string.Empty;
    [StringLength(500, ErrorMessage = "Çeviri açıklaması en fazla 500 karakter olabilir.")]
    public string? Description { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Name) && !string.IsNullOrWhiteSpace(Description))
            yield return new ValidationResult("Açıklama girildiğinde çeviri adı da girilmelidir.", [nameof(Name)]);
    }
}

public class ExtraServiceCreateDto
{
    public int Id { get; set; }

    public ExtraServicePricingType PricingType { get; set; }
    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }
    public string? IconClass { get; set; }

    public List<ExtraServiceTranslationDto> Translations { get; set; } = new();
}

public class RoomExtraServiceDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public int ExtraServiceId { get; set; }

    // Default / fallback alanlar
    public string ExtraServiceName { get; set; } = string.Empty;
    public string? Description { get; set; }

    public string? IconClass { get; set; }
    public ExtraServicePricingType PricingType { get; set; }
    public decimal Price { get; set; }

    public List<ExtraServiceTranslationDto> Translations { get; set; } = new();
}

public class ReservationExtraServiceDto
{
    public int ExtraServiceId { get; set; }
    public decimal Price { get; set; }
    public ExtraServicePricingType PricingType { get; set; }
    public decimal TotalAmount { get; set; }
    public string ExtraServiceName { get; set; } = string.Empty;
}
