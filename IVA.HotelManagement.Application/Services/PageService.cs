using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Heritage CMS sayfaları, her tenant için ortak. Kurallar:
//   • Slug PageSlug.IsValid'den geçmeden kaydedilmez — sayfa adresleri kök seviyede olduğu
//     için uygulamanın kendi yollarını gölgeleyebilirdi. Benzersizlik tenant içindedir.
//   • Metin ham HTML olarak saklanmaz/basılmaz; misafire SimpleMarkup ile çevrilir.
//   • Sorgular tenant filtresinden geçer; görsel işlemleri sayfa kimliğiyle birlikte doğrulanır.
public class PageService : IPageService
{
    private readonly ApplicationDbContext _context;

    public PageService(ApplicationDbContext context)
    {
        _context = context;
    }

    // ===== OKUMA =====

    public async Task<List<PageListDto>> GetAllAsync()
    {
        var pages = await _context.Pages
            .AsNoTracking()
            .Include(p => p.Translations).ThenInclude(t => t.Language)
            .Include(p => p.Images)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title)
            .ToListAsync();

        return pages.Select(ToListDto).ToList();
    }

    public async Task<List<PageListDto>> GetNavigationPagesAsync(string languageCode)
    {
        var pages = await _context.Pages
            .AsNoTracking()
            .Include(p => p.Translations).ThenInclude(t => t.Language)
            .Where(p => p.IsPublished && (p.ShowInMenu || p.ShowInFooter))
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title)
            .ToListAsync();

        return pages.Select(p =>
        {
            var dto = ToListDto(p);
            var translation = FindTranslation(p, languageCode);

            // Menü adı: dile ait kısa ad → dile ait başlık → temel kısa ad → temel başlık
            dto.MenuTitle = FirstFilled(
                translation?.MenuTitle, translation?.Title, p.MenuTitle, p.Title);
            dto.Title = FirstFilled(translation?.Title, p.Title);
            return dto;
        }).ToList();
    }

    public async Task<PageDetailDto?> GetBySlugAsync(string slug, string languageCode)
    {
        if (string.IsNullOrWhiteSpace(slug))
            return null;

        var normalized = slug.Trim().ToLowerInvariant();

        var page = await _context.Pages
            .AsNoTracking()
            .Include(p => p.Translations).ThenInclude(t => t.Language)
            .Include(p => p.Images)
            .FirstOrDefaultAsync(p => p.Slug == normalized && p.IsPublished);

        if (page == null)
            return null;

        var translation = FindTranslation(page, languageCode);

        // Özgün metin varsayılan dilde (asıl alanlarda). Başka bir dilde başlık ya da içerik eksikse özgün metne düşülür ve
        // sayfa bunu söyler (AGENTS §3.9; TranslationCoverageService de başlık + içerik dolu çeviriyi "tamam" sayar).
        var defaultLanguage = await _context.Languages.AsNoTracking()
            .Where(l => l.IsDefault).Select(l => l.Code).FirstOrDefaultAsync() ?? "tr";
        var fellBack = !string.IsNullOrWhiteSpace(languageCode)
            && !string.Equals(languageCode, defaultLanguage, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(translation?.Title)
                || (string.IsNullOrWhiteSpace(translation?.Content) && !string.IsNullOrWhiteSpace(page.Content)));

        return new PageDetailDto
        {
            Id = page.Id,
            Slug = page.Slug,
            PageType = page.PageType,
            Title = FirstFilled(translation?.Title, page.Title),
            Content = FirstFilled(translation?.Content, page.Content),
            MetaTitle = FirstFilled(translation?.MetaTitle, page.MetaTitle),
            MetaDescription = FirstFilled(translation?.MetaDescription, page.MetaDescription),
            CoverImagePath = page.CoverImagePath,
            LegalDocument = page.LegalDocument,
            Images = page.Images
                .OrderBy(i => i.DisplayOrder).ThenBy(i => i.Id)
                .Select(ToImageDto).ToList(),
            FallbackLanguageCode = fellBack ? defaultLanguage : null
        };
    }

    public async Task<PageEditDto?> GetForEditAsync(int id)
    {
        var page = await _context.Pages
            .AsNoTracking()
            .Include(p => p.Translations).ThenInclude(t => t.Language)
            .Include(p => p.Images)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (page == null)
            return null;

        var languages = await _context.Languages
            .AsNoTracking()
            .Where(l => l.IsActive)
            .OrderBy(l => l.Id)
            .ToListAsync();

        var dto = new PageEditDto
        {
            Id = page.Id,
            Slug = page.Slug,
            PageType = page.PageType,
            Title = page.Title,
            Content = page.Content,
            MenuTitle = page.MenuTitle,
            MetaTitle = page.MetaTitle,
            MetaDescription = page.MetaDescription,
            CoverImagePath = page.CoverImagePath,
            LegalDocument = page.LegalDocument,
            IsPublished = page.IsPublished,
            ShowInMenu = page.ShowInMenu,
            ShowInFooter = page.ShowInFooter,
            SortOrder = page.SortOrder,
            Images = page.Images
                .OrderBy(i => i.DisplayOrder).ThenBy(i => i.Id)
                .Select(ToImageDto).ToList()
        };

        // Aktif her dil için bir sekme — kaydı olmayan dil boş sekme olarak gelir
        foreach (var language in languages)
        {
            var existing = page.Translations.FirstOrDefault(t => t.LanguageId == language.Id);
            dto.Translations.Add(new PageTranslationDto
            {
                LanguageCode = language.Code,
                LanguageName = language.Name,
                Title = existing?.Title,
                Content = existing?.Content,
                MenuTitle = existing?.MenuTitle,
                MetaTitle = existing?.MetaTitle,
                MetaDescription = existing?.MetaDescription
            });
        }

        return dto;
    }

    public Task<List<string>> GetPublishedSlugsAsync() =>
        _context.Pages.AsNoTracking()
            .Where(p => p.IsPublished)
            .OrderBy(p => p.SortOrder)
            .Select(p => p.Slug)
            .ToListAsync();

    // ===== YAZMA =====

    public async Task<PageSaveResult> CreateAsync(PageEditDto dto)
    {
        var slug = await ValidateSlugAsync(dto.Slug, dto.Title, pageId: 0);
        if (slug.Error != null)
            return PageSaveResult.Fail(slug.Error);

        var page = new Page
        {
            Slug = slug.Value,
            PageType = dto.PageType,
            CreatedAt = DateTime.UtcNow
        };

        ApplyBaseFields(page, dto);
        _context.Pages.Add(page);
        await _context.SaveChangesAsync();

        await SaveTranslationsAsync(page.Id, dto.Translations);
        return PageSaveResult.Ok(page.Id);
    }

    public async Task<PageSaveResult> UpdateAsync(PageEditDto dto)
    {
        var page = await _context.Pages.FirstOrDefaultAsync(p => p.Id == dto.Id);
        if (page == null)
            return PageSaveResult.Fail("Sayfa bulunamadı.");

        var slug = await ValidateSlugAsync(dto.Slug, dto.Title, page.Id);
        if (slug.Error != null)
            return PageSaveResult.Fail(slug.Error);

        page.Slug = slug.Value;
        page.PageType = dto.PageType;
        page.UpdatedAt = DateTime.UtcNow;
        ApplyBaseFields(page, dto);

        await _context.SaveChangesAsync();
        await SaveTranslationsAsync(page.Id, dto.Translations);

        return PageSaveResult.Ok(page.Id);
    }

    // Heritage yasal sayfaları (Gizlilik, Mesafeli Satış, İptal-İade). Eksik olanlar yayında olmayan,
    // altbilgide gösterilecek, metni BOŞ sayfa olarak açılır: boş metin misafire güncel ayarlarla
    // doldurulan taslak demektir (LegalDrafts). Başlıklar taslağı olan aktif dillere de yazılır.
    // Önerilen adres doluysa sona -2, -3… eklenir; var olan sayfaya dokunulmaz.
    public async Task<int> CreateMissingLegalPagesAsync()
    {
        var existing = await _context.Pages
            .Where(p => p.LegalDocument != null)
            .Select(p => p.LegalDocument!)
            .ToListAsync();

        var languages = await _context.Languages.AsNoTracking()
            .Where(l => l.IsActive)
            .ToListAsync();
        var defaultCode = languages.FirstOrDefault(l => l.IsDefault)?.Code ?? "tr";
        var nextOrder = (await _context.Pages.Select(p => (int?)p.SortOrder).MaxAsync() ?? 0) + 1;

        var created = 0;
        foreach (var document in LegalDrafts.Documents.Where(d => !existing.Contains(d)))
        {
            var slug = await FreeSlugAsync(LegalDrafts.DefaultSlug(document));
            var page = new Page
            {
                Slug = slug,
                PageType = PageType.Content,
                LegalDocument = document,
                Title = LegalDrafts.Title(document, defaultCode),
                IsPublished = false,
                ShowInFooter = true,
                SortOrder = nextOrder++,
                CreatedAt = DateTime.UtcNow
            };
            foreach (var language in languages.Where(l => l.Code != defaultCode && LegalDrafts.Has(l.Code)))
            {
                page.Translations.Add(new PageTranslation
                {
                    LanguageId = language.Id,
                    Title = LegalDrafts.Title(document, language.Code)
                });
            }
            _context.Pages.Add(page);
            created++;
        }

        if (created > 0)
            await _context.SaveChangesAsync();
        return created;
    }

    private async Task<string> FreeSlugAsync(string baseSlug)
    {
        var taken = await _context.Pages
            .Where(p => p.Slug == baseSlug || p.Slug.StartsWith(baseSlug + "-"))
            .Select(p => p.Slug)
            .ToListAsync();
        var slug = baseSlug;
        for (var n = 2; taken.Contains(slug); n++)
            slug = $"{baseSlug}-{n}";
        return slug;
    }

    public async Task<bool> DeleteAsync(int id)
    {
        var page = await _context.Pages
            .Include(p => p.Images)
            .Include(p => p.Translations)
            .FirstOrDefaultAsync(p => p.Id == id);

        if (page == null)
            return false;

        // Görsel dosyalarının diskten silinmesi çağıran tarafın işi (FileUploadService Web'de).
        _context.Pages.Remove(page);
        await _context.SaveChangesAsync();
        return true;
    }

    // ===== GÖRSELLER =====

    public async Task<int> AddImageAsync(int pageId, string filePath, string? altText)
    {
        if (!await _context.Pages.AnyAsync(p => p.Id == pageId))
            throw new InvalidOperationException("Sayfa bulunamadı.");

        var nextOrder = await _context.PageImages
            .Where(i => i.PageId == pageId)
            .Select(i => (int?)i.DisplayOrder)
            .MaxAsync() ?? -1;

        var image = new PageImage
        {
            PageId = pageId,
            FilePath = filePath,
            AltText = Trimmed(altText),
            DisplayOrder = nextOrder + 1,
            CreatedAt = DateTime.UtcNow
        };

        _context.PageImages.Add(image);
        await _context.SaveChangesAsync();
        return image.Id;
    }

    public async Task<string?> DeleteImageAsync(int pageId, int imageId)
    {
        var image = await _context.PageImages.FirstOrDefaultAsync(i => i.Id == imageId && i.PageId == pageId);
        if (image == null)
            return null;

        var path = image.FilePath;
        _context.PageImages.Remove(image);
        await _context.SaveChangesAsync();
        return path;   // dosyayı silmek çağıranın işi
    }

    public async Task UpdateImageOrderAsync(int pageId, IReadOnlyList<int> orderedImageIds)
    {
        var images = await _context.PageImages
            .Where(i => i.PageId == pageId)
            .ToListAsync();

        for (var i = 0; i < orderedImageIds.Count; i++)
        {
            var image = images.FirstOrDefault(x => x.Id == orderedImageIds[i]);
            if (image != null)
                image.DisplayOrder = i;
        }

        await _context.SaveChangesAsync();
    }

    // 04.10.2026: kategori de burada; görsel başka bir sayfanınsa dokunulmaz (formdan kimlik uydurulamaz).
    public async Task UpdateImageTextAsync(int pageId, int imageId, string? altText, string? caption, GalleryCategory category)
    {
        var image = await _context.PageImages.FirstOrDefaultAsync(i => i.Id == imageId && i.PageId == pageId);
        if (image == null)
            return;

        image.AltText = Trimmed(altText);
        image.Caption = Trimmed(caption);
        image.Category = Enum.IsDefined(category) ? category : GalleryCategory.None;
        await _context.SaveChangesAsync();
    }

    // ===== YARDIMCILAR =====

    private void ApplyBaseFields(Page page, PageEditDto dto)
    {
        page.Title = dto.Title.Trim();
        page.Content = Trimmed(dto.Content);
        page.MenuTitle = Trimmed(dto.MenuTitle);
        page.MetaTitle = Trimmed(dto.MetaTitle);
        page.MetaDescription = Trimmed(dto.MetaDescription);
        page.CoverImagePath = UploadPath(dto.CoverImagePath);
        page.IsPublished = dto.IsPublished;
        page.ShowInMenu = dto.ShowInMenu;
        page.ShowInFooter = dto.ShowInFooter;
        page.SortOrder = dto.SortOrder;
    }

    private async Task<(string Value, string? Error)> ValidateSlugAsync(string? slug, string title, int pageId)
    {
        // Slug boş bırakıldıysa başlıktan üretilir — panelde zorunlu alan olmasın.
        var candidate = PageSlug.Normalize(string.IsNullOrWhiteSpace(slug) ? title : slug);

        if (string.IsNullOrEmpty(candidate))
            return ("", "Adres (slug) üretilemedi. Başlık veya adres alanını doldurun.");

        if (PageSlug.IsReserved(candidate))
            return ("", $"\"{candidate}\" sistem tarafından kullanılıyor, başka bir adres seçin.");

        if (!PageSlug.IsValid(candidate))
            return ("", "Adres yalnızca küçük harf, rakam ve tire içerebilir.");

        var taken = await _context.Pages
            .AnyAsync(p => p.Slug == candidate && p.Id != pageId);

        return taken
            ? ("", $"\"{candidate}\" adresi başka bir sayfada kullanılıyor.")
            : (candidate, null);
    }

    private async Task SaveTranslationsAsync(int pageId, List<PageTranslationDto> translations)
    {
        if (translations.Count == 0)
            return;

        var languages = await _context.Languages
            .Where(l => l.IsActive)
            .ToListAsync();

        var existing = await _context.PageTranslations
            .Where(t => t.PageId == pageId)
            .ToListAsync();

        foreach (var dto in translations)
        {
            var language = languages.FirstOrDefault(l =>
                string.Equals(l.Code, dto.LanguageCode, StringComparison.OrdinalIgnoreCase));
            if (language == null)
                continue;

            var record = existing.FirstOrDefault(t => t.LanguageId == language.Id);
            var allEmpty = string.IsNullOrWhiteSpace(dto.Title)
                && string.IsNullOrWhiteSpace(dto.Content)
                && string.IsNullOrWhiteSpace(dto.MenuTitle)
                && string.IsNullOrWhiteSpace(dto.MetaTitle)
                && string.IsNullOrWhiteSpace(dto.MetaDescription);

            if (allEmpty)
            {
                // Tüm alanlar boşaltıldıysa çeviri kaydı tutulmaz — temel metne düşülür.
                if (record != null)
                    _context.PageTranslations.Remove(record);
                continue;
            }

            if (record == null)
            {
                record = new PageTranslation { PageId = pageId, LanguageId = language.Id };
                _context.PageTranslations.Add(record);
            }

            record.Title = Trimmed(dto.Title);
            record.Content = Trimmed(dto.Content);
            record.MenuTitle = Trimmed(dto.MenuTitle);
            record.MetaTitle = Trimmed(dto.MetaTitle);
            record.MetaDescription = Trimmed(dto.MetaDescription);
            record.UpdatedAt = DateTime.UtcNow;
        }

        await _context.SaveChangesAsync();
    }

    private static PageTranslation? FindTranslation(Page page, string? languageCode) =>
        string.IsNullOrWhiteSpace(languageCode)
            ? null
            : page.Translations.FirstOrDefault(t =>
                t.Language != null &&
                string.Equals(t.Language.Code, languageCode, StringComparison.OrdinalIgnoreCase));

    private static PageListDto ToListDto(Page page) => new()
    {
        Id = page.Id,
        Slug = page.Slug,
        PageType = page.PageType,
        Title = page.Title,
        MenuTitle = FirstFilled(page.MenuTitle, page.Title),
        IsPublished = page.IsPublished,
        ShowInMenu = page.ShowInMenu,
        ShowInFooter = page.ShowInFooter,
        SortOrder = page.SortOrder,
        ImageCount = page.Images.Count,
        LegalDocument = page.LegalDocument,
        UpdatedAt = page.UpdatedAt,
        // "Çevirisi var" = o dilde en azından başlık ve içerik dolu. Metni boş yasal sayfada içerik,
        // taslağı olan dillerde (LegalDrafts.Languages) otomatik basıldığı için başlık yeter.
        TranslatedLanguages = page.Translations
            .Where(t => t.Language != null
                && !string.IsNullOrWhiteSpace(t.Title)
                && (!string.IsNullOrWhiteSpace(t.Content)
                    || (page.LegalDocument != null && string.IsNullOrWhiteSpace(page.Content) && LegalDrafts.Has(t.Language.Code))))
            .Select(t => t.Language.Code)
            .ToList()
    };

    private static PageImageDto ToImageDto(PageImage image) => new()
    {
        Id = image.Id,
        FilePath = image.FilePath,
        AltText = image.AltText,
        Caption = image.Caption,
        DisplayOrder = image.DisplayOrder,
        Category = image.Category
    };

    private static string FirstFilled(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return string.Empty;
    }

    // Kapak yalnız yüklenmiş bir dosya olabilir; dış adres, script şeması ve üst dizin kabul edilmez.
    private static string? UploadPath(string? value)
    {
        var path = Trimmed(value);
        return path != null && path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase)
            && !path.Contains("..") && !path.Contains('\\') ? path : null;
    }

    private static string? Trimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
