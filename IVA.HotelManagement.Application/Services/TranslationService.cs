using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using ClosedXML.Excel;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace IVA.HotelManagement.Application.Services;

public class TranslationService : ITranslationService
{
    private readonly ApplicationDbContext _context;
    private readonly TenantMemoryCache _cache;
    private const string CachePrefix = "translations_";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(1);

    public TranslationService(ApplicationDbContext context, TenantMemoryCache cache)
    {
        _context = context;
        _cache = cache;
    }

    // ===================================================================
    // MÜŞTER İ TARAFI (CACHE'Lİ)
    // ===================================================================

    public async Task<Dictionary<string, string>> GetTranslationsForLanguageAsync(string languageCode)
    {
        var cacheKey = CachePrefix + languageCode;

        if (_cache.TryGetValue(cacheKey, out Dictionary<string, string>? cached) && cached != null)
            return cached;

        var translations = await _context.Translations
            .Include(t => t.Language)
            .Where(t => t.Language.Code == languageCode && t.Language.IsActive)
            .ToDictionaryAsync(t => t.Key, t => t.Value);

        _cache.Set(cacheKey, translations, CacheDuration);
        return translations;
    }

    public async Task<string> GetTranslationAsync(string languageCode, string key, string? fallback = null)
    {
        var translations = await GetTranslationsForLanguageAsync(languageCode);

        if (translations.TryGetValue(key, out var value))
            return value;

        // Fallback: varsayılan dilde ara
        if (fallback != null) return fallback;

        var defaultLang = await _context.Languages.FirstOrDefaultAsync(l => l.IsDefault);
        if (defaultLang != null && defaultLang.Code != languageCode)
        {
            var defaultTranslations = await GetTranslationsForLanguageAsync(defaultLang.Code);
            if (defaultTranslations.TryGetValue(key, out var defaultValue))
                return defaultValue;
        }

        // Son çare: key'in kendisini döndür
        return $"[{key}]";
    }

    public void InvalidateCache(string? languageCode = null)
    {
        if (languageCode != null)
        {
            _cache.Remove(CachePrefix + languageCode);
        }
        else
        {
            // Tüm dillerin cache'ini temizle
            var languages = _context.Languages.Select(l => l.Code).ToList();
            foreach (var code in languages)
                _cache.Remove(CachePrefix + code);
        }
    }

    // ===================================================================
    // ÇEVİRİ YÖNETİMİ (ADMIN)
    // ===================================================================

    public async Task<TranslationManagementDto> GetTranslationManagementAsync(
        string? section = null, string? search = null,
        string? status = null, string? languageCode = null)
    {
        var languages = await _context.Languages
            .OrderBy(l => l.DisplayOrder)
            .Select(l => new LanguageDto
            {
                Id = l.Id,
                Code = l.Code,
                Name = l.Name,
                NativeName = l.NativeName,
                FlagIcon = l.FlagIcon,
                IsRtl = l.IsRtl,
                IsDefault = l.IsDefault,
                IsActive = l.IsActive,
                DisplayOrder = l.DisplayOrder,
                TranslationCount = l.Translations.Count()
            })
            .ToListAsync();

        // Tüm key'leri topla (herhangi bir dilde tanımlı)
        var allTranslations = await _context.Translations
            .Include(t => t.Language)
            .ToListAsync();

        var allKeys = allTranslations
            .Select(t => new { t.Key, t.Section })
            .Distinct()
            .ToList();

        // Section filtresi
        if (!string.IsNullOrEmpty(section))
            allKeys = allKeys.Where(k => k.Section == section).ToList();

        // Arama filtresi
        if (!string.IsNullOrEmpty(search))
        {
            var searchLower = search.ToLower();
            var matchingKeys = allTranslations
                .Where(t => t.Key.ToLower().Contains(searchLower) || t.Value.ToLower().Contains(searchLower))
                .Select(t => t.Key)
                .Distinct()
                .ToHashSet();
            allKeys = allKeys.Where(k => matchingKeys.Contains(k.Key)).ToList();
        }

        // Bulk DTO oluştur
        var bulkList = allKeys
            .OrderBy(k => k.Section)
            .ThenBy(k => k.Key)
            .Select(k =>
            {
                var values = new Dictionary<string, string>();
                foreach (var lang in languages)
                {
                    var translation = allTranslations
                        .FirstOrDefault(t => t.Key == k.Key && t.LanguageId == lang.Id);
                    values[lang.Code] = translation?.Value ?? "";
                }

                return new TranslationBulkDto
                {
                    Key = k.Key,
                    Section = k.Section,
                    Values = values
                };
            })
            .ToList();

        // Status filtresi (missing/completed)
        if (!string.IsNullOrEmpty(status) && status != "all" && !string.IsNullOrEmpty(languageCode))
        {
            if (status == "missing")
                bulkList = bulkList.Where(b => string.IsNullOrEmpty(b.Values.GetValueOrDefault(languageCode))).ToList();
            else if (status == "completed")
                bulkList = bulkList.Where(b => !string.IsNullOrEmpty(b.Values.GetValueOrDefault(languageCode))).ToList();
        }

        // Eksik çeviri sayıları
        var missingCounts = new Dictionary<string, int>();
        var totalKeyCount = allTranslations.Select(t => t.Key).Distinct().Count();
        foreach (var lang in languages)
        {
            var langTransCount = allTranslations.Count(t => t.LanguageId == lang.Id);
            missingCounts[lang.Code] = totalKeyCount - langTransCount;
            if (missingCounts[lang.Code] < 0) missingCounts[lang.Code] = 0;
            lang.MissingTranslationCount = missingCounts[lang.Code];
        }

        var sections = allTranslations
            .Select(t => t.Section)
            .Distinct()
            .OrderBy(s => s)
            .ToList();

        return new TranslationManagementDto
        {
            Languages = languages,
            Translations = bulkList,
            Sections = sections,
            TotalKeys = totalKeyCount,
            MissingCounts = missingCounts,
            FilterSection = section,
            FilterSearch = search,
            FilterStatus = status,
            FilterLanguage = languageCode
        };
    }

    public async Task<(bool Success, string? Error)> SaveTranslationAsync(int languageId, string key, string value, string section)
    {
        var language = await _context.Languages.FindAsync(languageId);
        if (language == null) return (false, "Dil bulunamadı.");

        var existing = await _context.Translations
            .FirstOrDefaultAsync(t => t.LanguageId == languageId && t.Key == key);

        if (existing != null)
        {
            existing.Value = value;
            existing.Section = section;
            existing.UpdatedAt = DateTime.UtcNow;
        }
        else
        {
            _context.Translations.Add(new Translation
            {
                LanguageId = languageId,
                Key = key.Trim(),
                Value = value,
                Section = section.Trim().ToLower(),
                UpdatedAt = DateTime.UtcNow
            });
        }

        await _context.SaveChangesAsync();
        InvalidateCache(language.Code);
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteTranslationKeyAsync(string key)
    {
        var translations = await _context.Translations
            .Where(t => t.Key == key)
            .ToListAsync();

        if (!translations.Any()) return (false, "Çeviri anahtarı bulunamadı.");

        _context.Translations.RemoveRange(translations);
        await _context.SaveChangesAsync();
        InvalidateCache();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> AddKeyAsync(string key, string section, Dictionary<string, string>? values = null)
    {
        key = key.Trim().ToLower();
        section = section.Trim().ToLower();

        // Key zaten var mı?
        if (await _context.Translations.AnyAsync(t => t.Key == key))
            return (false, $"'{key}' anahtarı zaten mevcut.");

        var languages = await _context.Languages.ToListAsync();

        foreach (var lang in languages)
        {
            var value = values?.GetValueOrDefault(lang.Code) ?? "";
            _context.Translations.Add(new Translation
            {
                LanguageId = lang.Id,
                Key = key,
                Value = value,
                Section = section,
                UpdatedAt = DateTime.UtcNow
            });
        }

        await _context.SaveChangesAsync();
        InvalidateCache();
        return (true, null);
    }

    // ===================================================================
    // EXCEL IMPORT / EXPORT
    // ===================================================================

    public async Task<TranslationImportResult> ImportFromExcelAsync(Stream excelStream)
    {
        var result = new TranslationImportResult();

        try
        {
            using var workbook = new XLWorkbook(excelStream);
            var ws = workbook.Worksheets.FirstOrDefault();
            if (ws == null)
            {
                result.Errors++;
                result.ErrorMessages.Add("Excel dosyasında sayfa bulunamadı.");
                return result;
            }

            var languages = await _context.Languages.ToListAsync();

            // Header: Key | Section | tr | en | ar | ...
            var headerRow = ws.Row(1);
            var langColumns = new Dictionary<string, int>(); // langCode -> column index

            for (int col = 3; col <= ws.ColumnsUsed().Count(); col++)
            {
                var code = headerRow.Cell(col).GetString().Trim().ToLower();
                var lang = languages.FirstOrDefault(l => l.Code == code);
                if (lang != null)
                    langColumns[code] = col;
            }

            if (!langColumns.Any())
            {
                result.Errors++;
                result.ErrorMessages.Add("Excel başlık satırında tanımlı dil kodu bulunamadı. Beklenen format: Key | Section | tr | en | ar");
                return result;
            }

            var existingTranslations = await _context.Translations.ToListAsync();

            for (int row = 2; row <= ws.RowsUsed().Count(); row++)
            {
                var key = ws.Cell(row, 1).GetString().Trim().ToLower();
                var section = ws.Cell(row, 2).GetString().Trim().ToLower();

                if (string.IsNullOrEmpty(key))
                {
                    result.Skipped++;
                    continue;
                }

                foreach (var (langCode, colIndex) in langColumns)
                {
                    var value = ws.Cell(row, colIndex).GetString().Trim();
                    if (string.IsNullOrEmpty(value))
                    {
                        result.Skipped++;
                        continue;
                    }

                    var lang = languages.First(l => l.Code == langCode);
                    var existing = existingTranslations
                        .FirstOrDefault(t => t.Key == key && t.LanguageId == lang.Id);

                    try
                    {
                        if (existing != null)
                        {
                            if (existing.Value != value)
                            {
                                existing.Value = value;
                                existing.Section = section;
                                existing.UpdatedAt = DateTime.UtcNow;
                                result.Updated++;
                            }
                            else
                            {
                                result.Skipped++;
                            }
                        }
                        else
                        {
                            _context.Translations.Add(new Translation
                            {
                                LanguageId = lang.Id,
                                Key = key,
                                Value = value,
                                Section = section,
                                UpdatedAt = DateTime.UtcNow
                            });
                            result.Added++;
                        }
                    }
                    catch (Exception ex)
                    {
                        result.Errors++;
                        result.ErrorMessages.Add($"Satır {row}, {langCode}: {ex.Message}");
                    }
                }
            }

            await _context.SaveChangesAsync();
            InvalidateCache();
        }
        catch (Exception ex)
        {
            result.Errors++;
            result.ErrorMessages.Add($"Excel okuma hatası: {ex.Message}");
        }

        return result;
    }

    public async Task<byte[]> ExportToExcelAsync(string? section = null)
    {
        var languages = await _context.Languages
            .OrderBy(l => l.DisplayOrder)
            .ToListAsync();

        var query = _context.Translations.AsQueryable();
        if (!string.IsNullOrEmpty(section))
            query = query.Where(t => t.Section == section);

        var translations = await query.ToListAsync();
        var keys = translations
            .Select(t => new { t.Key, t.Section })
            .Distinct()
            .OrderBy(k => k.Section)
            .ThenBy(k => k.Key)
            .ToList();

        using var workbook = BundledDocumentFonts.CreateWorkbook();
        var ws = workbook.Worksheets.Add("Translations");

        // Header
        ws.Cell(1, 1).Value = "Key";
        ws.Cell(1, 2).Value = "Section";
        for (int i = 0; i < languages.Count; i++)
        {
            ws.Cell(1, 3 + i).Value = languages[i].Code;
        }

        // Header styling
        var headerRange = ws.Range(1, 1, 1, 2 + languages.Count);
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#2C5530");
        headerRange.Style.Font.FontColor = XLColor.White;

        // Data
        for (int r = 0; r < keys.Count; r++)
        {
            ws.Cell(r + 2, 1).Value = keys[r].Key;
            ws.Cell(r + 2, 2).Value = keys[r].Section;

            for (int c = 0; c < languages.Count; c++)
            {
                var translation = translations
                    .FirstOrDefault(t => t.Key == keys[r].Key && t.LanguageId == languages[c].Id);
                ws.Cell(r + 2, 3 + c).Value = translation?.Value ?? "";

                // Eksik çevirileri vurgula
                if (translation == null || string.IsNullOrEmpty(translation.Value))
                {
                    ws.Cell(r + 2, 3 + c).Style.Fill.BackgroundColor = XLColor.FromHtml("#FFF3CD");
                }
            }
        }

        // Auto-fit
        ws.Columns().AdjustToContents();
        ws.Column(1).Width = 35;
        ws.Column(2).Width = 15;

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    // ===================================================================
    // İSTATİSTİK
    // ===================================================================

    public async Task<Dictionary<string, int>> GetMissingCountsAsync()
    {
        var languages = await _context.Languages.ToListAsync();
        var totalKeys = await _context.Translations
            .Select(t => t.Key)
            .Distinct()
            .CountAsync();

        var result = new Dictionary<string, int>();
        foreach (var lang in languages)
        {
            var langCount = await _context.Translations
                .CountAsync(t => t.LanguageId == lang.Id);
            result[lang.Code] = Math.Max(0, totalKeys - langCount);
        }

        return result;
    }

    public async Task<List<string>> GetAllSectionsAsync()
    {
        return await _context.Translations
            .Select(t => t.Section)
            .Distinct()
            .OrderBy(s => s)
            .ToListAsync();
    }

    public async Task<List<string>> GetAllKeysAsync()
    {
        return await _context.Translations
            .Select(t => t.Key)
            .Distinct()
            .OrderBy(k => k)
            .ToListAsync();
    }
}
