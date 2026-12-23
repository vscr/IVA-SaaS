using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface ILanguageService
{
    Task<List<LanguageDto>> GetAllLanguagesAsync();
    Task<List<LanguageDto>> GetActiveLanguagesAsync();
    Task<LanguageDto?> GetLanguageByIdAsync(int id);
    Task<LanguageDto?> GetLanguageByCodeAsync(string code);
    Task<LanguageDto?> GetDefaultLanguageAsync();
    Task<(bool Success, string? Error)> CreateLanguageAsync(LanguageCreateDto dto);
    Task<(bool Success, string? Error)> UpdateLanguageAsync(LanguageDto dto);
    Task<(bool Success, string? Error)> DeleteLanguageAsync(int id);
    Task<(bool Success, string? Error)> SetDefaultLanguageAsync(int id);
}

public interface ITranslationService
{
    // Çeviri yönetimi
    Task<TranslationManagementDto> GetTranslationManagementAsync(
        string? section = null, string? search = null,
        string? status = null, string? languageCode = null);

    // Tek çeviri CRUD
    Task<(bool Success, string? Error)> SaveTranslationAsync(int languageId, string key, string value, string section);
    Task<(bool Success, string? Error)> DeleteTranslationKeyAsync(string key);
    Task<(bool Success, string? Error)> AddKeyAsync(string key, string section, Dictionary<string, string>? values = null);

    // Toplu işlemler
    Task<TranslationImportResult> ImportFromExcelAsync(Stream excelStream);
    Task<byte[]> ExportToExcelAsync(string? section = null);

    // Müşteri tarafı (cache'li)
    Task<Dictionary<string, string>> GetTranslationsForLanguageAsync(string languageCode);
    Task<string> GetTranslationAsync(string languageCode, string key, string? fallback = null);
    void InvalidateCache(string? languageCode = null);

    // İstatistik
    Task<Dictionary<string, int>> GetMissingCountsAsync();
    Task<List<string>> GetAllSectionsAsync();
    Task<List<string>> GetAllKeysAsync();
}