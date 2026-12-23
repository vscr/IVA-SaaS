using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class LanguageService : ILanguageService
{
    private readonly ApplicationDbContext _context;

    public LanguageService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<List<LanguageDto>> GetAllLanguagesAsync()
    {
        var defaultLang = await _context.Languages.FirstOrDefaultAsync(l => l.IsDefault);
        int totalKeys = defaultLang != null
            ? await _context.Translations.Where(t => t.LanguageId == defaultLang.Id).CountAsync()
            : 0;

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

        // Eksik çeviri sayısını hesapla
        foreach (var lang in languages)
        {
            lang.MissingTranslationCount = totalKeys - lang.TranslationCount;
            if (lang.MissingTranslationCount < 0) lang.MissingTranslationCount = 0;
        }

        return languages;
    }

    public async Task<List<LanguageDto>> GetActiveLanguagesAsync()
    {
        var languages = await _context.Languages
            .Where(l => l.IsActive)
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
                DisplayOrder = l.DisplayOrder
            })
            .ToListAsync();

        // Otelin site dilleri (SiteLanguages): global aktif dillerden yalnız bu otelde açık olanlar. Ayar yoksa hepsi.
        var allowed = await SiteLanguageSetAsync();
        return allowed == null
            ? languages
            : languages.Where(l => SiteLanguages.Allows(allowed, l.Code, l.IsDefault)).ToList();
    }

    private async Task<IReadOnlySet<string>?> SiteLanguageSetAsync() =>
        SiteLanguages.Parse(await _context.SiteSettings.AsNoTracking()
            .Where(s => s.Key == SiteLanguages.SettingKey)
            .Select(s => s.Value)
            .FirstOrDefaultAsync());

    public async Task<LanguageDto?> GetLanguageByIdAsync(int id)
    {
        return await _context.Languages
            .Where(l => l.Id == id)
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
            .FirstOrDefaultAsync();
    }

    public async Task<LanguageDto?> GetLanguageByCodeAsync(string code)
    {
        return await _context.Languages
            .Where(l => l.Code == code)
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
                DisplayOrder = l.DisplayOrder
            })
            .FirstOrDefaultAsync();
    }

    public async Task<LanguageDto?> GetDefaultLanguageAsync()
    {
        return await _context.Languages
            .Where(l => l.IsDefault)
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
                DisplayOrder = l.DisplayOrder
            })
            .FirstOrDefaultAsync();
    }

    public async Task<(bool Success, string? Error)> CreateLanguageAsync(LanguageCreateDto dto)
    {
        // Kod unique kontrolü
        if (await _context.Languages.AnyAsync(l => l.Code == dto.Code.ToLower().Trim()))
            return (false, $"'{dto.Code}' kodu zaten kullanılıyor.");

        var language = new Language
        {
            Code = dto.Code.ToLower().Trim(),
            Name = dto.Name.Trim(),
            NativeName = dto.NativeName.Trim(),
            FlagIcon = dto.FlagIcon.Trim(),
            IsRtl = dto.IsRtl,
            IsDefault = dto.IsDefault,
            IsActive = dto.IsActive,
            DisplayOrder = dto.DisplayOrder
        };

        // Eğer varsayılan olarak eklendiyse diğerlerini güncelle
        if (dto.IsDefault)
        {
            var others = await _context.Languages.Where(l => l.IsDefault).ToListAsync();
            foreach (var other in others) other.IsDefault = false;
        }

        _context.Languages.Add(language);
        await _context.SaveChangesAsync();

        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateLanguageAsync(LanguageDto dto)
    {
        var language = await _context.Languages.FindAsync(dto.Id);
        if (language == null) return (false, "Dil bulunamadı.");

        // Kod unique kontrolü (kendisi hariç)
        if (await _context.Languages.AnyAsync(l => l.Code == dto.Code.ToLower().Trim() && l.Id != dto.Id))
            return (false, $"'{dto.Code}' kodu başka bir dil tarafından kullanılıyor.");

        language.Code = dto.Code.ToLower().Trim();
        language.Name = dto.Name.Trim();
        language.NativeName = dto.NativeName.Trim();
        language.FlagIcon = dto.FlagIcon.Trim();
        language.IsRtl = dto.IsRtl;
        language.IsDefault = dto.IsDefault;
        language.IsActive = dto.IsActive;
        language.DisplayOrder = dto.DisplayOrder;

        if (dto.IsDefault)
        {
            var others = await _context.Languages
                .Where(l => l.IsDefault && l.Id != dto.Id)
                .ToListAsync();
            foreach (var other in others) other.IsDefault = false;
        }

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> DeleteLanguageAsync(int id)
    {
        var language = await _context.Languages.FindAsync(id);
        if (language == null) return (false, "Dil bulunamadı.");
        if (language.IsDefault) return (false, "Varsayılan dil silinemez.");

        // Cascade delete ile çeviriler de silinecek
        _context.Languages.Remove(language);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> SetDefaultLanguageAsync(int id)
    {
        var language = await _context.Languages.FindAsync(id);
        if (language == null) return (false, "Dil bulunamadı.");

        // Tüm dillerin default'ını kaldır
        var all = await _context.Languages.ToListAsync();
        foreach (var l in all) l.IsDefault = (l.Id == id);

        await _context.SaveChangesAsync();
        return (true, null);
    }
}