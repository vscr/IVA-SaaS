namespace IVA.HotelManagement.Core.DTOs;

// === LANGUAGE DTOs ===

public class LanguageDto
{
    public int Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NativeName { get; set; } = string.Empty;
    public string FlagIcon { get; set; } = string.Empty;
    public bool IsRtl { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; }
    public int DisplayOrder { get; set; }
    public int TranslationCount { get; set; }
    public int MissingTranslationCount { get; set; }
}

public class LanguageCreateDto
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NativeName { get; set; } = string.Empty;
    public string FlagIcon { get; set; } = string.Empty;
    public bool IsRtl { get; set; }
    public bool IsDefault { get; set; }
    public bool IsActive { get; set; } = true;
    public int DisplayOrder { get; set; }
}

// === TRANSLATION DTOs ===

public class TranslationDto
{
    public int Id { get; set; }
    public int LanguageId { get; set; }
    public string LanguageCode { get; set; } = string.Empty;
    public string LanguageName { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Section { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
}

public class TranslationEditDto
{
    public int Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Section { get; set; } = string.Empty;
}

public class TranslationBulkDto
{
    public string Key { get; set; } = string.Empty;
    public string Section { get; set; } = string.Empty;
    public Dictionary<string, string> Values { get; set; } = new(); // langCode -> value
}

/// <summary>
/// Çeviri yönetimi sayfası için ana model
/// </summary>
public class TranslationManagementDto
{
    public List<LanguageDto> Languages { get; set; } = new();
    public List<TranslationBulkDto> Translations { get; set; } = new();
    public List<string> Sections { get; set; } = new();
    public int TotalKeys { get; set; }
    public Dictionary<string, int> MissingCounts { get; set; } = new(); // langCode -> missing count

    // Filtre state
    public string? FilterSection { get; set; }
    public string? FilterSearch { get; set; }
    public string? FilterStatus { get; set; } // "all", "missing", "completed"
    public string? FilterLanguage { get; set; } // missing/completed hangi dil için
}

/// <summary>
/// Excel import sonucu
/// </summary>
public class TranslationImportResult
{
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Errors { get; set; }
    public List<string> ErrorMessages { get; set; } = new();
}