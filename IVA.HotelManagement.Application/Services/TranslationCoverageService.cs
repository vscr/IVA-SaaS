using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Heritage TranslationCoverageService (T3e): panelde "bu dil yayına hazır mı?" sorusuna tek cevap.
// Kalemler: arayüz anahtarları, oda metinleri, oda tipleri, içerik sayfaları, yasal metinler, iptal koşulları.
//
// "Çevrilmiş" sayılma ölçütü her kalemde AYNI: misafire görünen asıl alanlar dolu olmalı.
// Yalnızca başlığı girilmiş bir oda/sayfa "çevrildi" sayılsaydı gösterge yanıltıcı olurdu.
//
// SaaS farkı (yasal metinler): Heritage yasal metinleri dil ekli site ayarlarında tutar; hedefte yasal belgeler CMS
// sayfasıdır (Page.LegalDocument). Misafire gösterilen belgeler yayındaki yasal sayfalardır (GuestLegalDocuments ile
// aynı seçim) ve bunlar "İçerik sayfaları"nda ayrıca sayılmaz.
public class TranslationCoverageService : ITranslationCoverageService
{
    private readonly ApplicationDbContext _context;
    private readonly ISiteSettingService _settingService;

    public TranslationCoverageService(ApplicationDbContext context, ISiteSettingService settingService)
    {
        _context = context;
        _settingService = settingService;
    }

    public async Task<List<LanguageCoverage>> GetCoverageAsync(bool includeInactive = false)
    {
        // Bu otelin sitesinde kapalı dil (SiteLanguages) pasif sayılır: panoda eksik uyarısı üretmez.
        var siteLanguages = SiteLanguages.Parse(await _context.SiteSettings.AsNoTracking()
            .Where(s => s.Key == SiteLanguages.SettingKey).Select(s => s.Value).FirstOrDefaultAsync());
        bool SiteActive(IVA.HotelManagement.Core.Entities.Language l) =>
            l.IsActive && SiteLanguages.Allows(siteLanguages, l.Code, l.IsDefault);

        var languages = (await _context.Languages
            .AsNoTracking()
            .OrderBy(l => l.DisplayOrder)
            .ToListAsync())
            .Where(l => includeInactive || SiteActive(l))
            .ToList();

        if (languages.Count == 0)
            return [];

        // Toplamlar: arayüz anahtarı sayısı = tüm diller arasındaki ayrık anahtar sayısı
        var totalUiKeys = await _context.Translations.Select(t => t.Key).Distinct().CountAsync();
        var totalRooms = await _context.Rooms.CountAsync(r => r.IsActive);
        var totalPages = await _context.Pages.CountAsync(p => p.LegalDocument == null);

        // Yayındaki yasal sayfalar, belge başına bir sayfa (GuestLegalDocuments: SortOrder'a göre ilki).
        var legalPages = (await _context.Pages.AsNoTracking()
                .Where(p => p.IsPublished && p.LegalDocument != null)
                .OrderBy(p => p.SortOrder).ThenBy(p => p.Id)
                .Select(p => new
                {
                    p.LegalDocument,
                    HasContent = p.Content != null && p.Content.Trim() != "",
                    TranslatedLanguageIds = p.Translations
                        .Where(t => t.Content != null && t.Content.Trim() != "")
                        .Select(t => t.LanguageId).ToList()
                })
                .ToListAsync())
            .Where(p => LegalDrafts.IsKnown(p.LegalDocument))
            .DistinctBy(p => p.LegalDocument)
            .ToList();
        var totalLegal = legalPages.Count;
        CoverageItem[] LegalItem(int done) => totalLegal == 0 ? [] : [new CoverageItem("Yasal metinler", done, totalLegal, Gate: true)];
        // Oda tipi adları; tip yoksa kalem hiç gösterilmez.
        var totalTypes = await _context.RoomTypes.CountAsync();
        var typeDone = await _context.RoomTypeTranslations
            .Where(t => t.Name != null && t.Name != "")
            .GroupBy(t => t.LanguageId)
            .Select(g => new { LanguageId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LanguageId, x => x.Count);

        var uiDone = await _context.Translations
            .Where(t => t.Value != null && t.Value != "")
            .GroupBy(t => t.LanguageId)
            .Select(g => new { LanguageId = g.Key, Count = g.Select(t => t.Key).Distinct().Count() })
            .ToDictionaryAsync(x => x.LanguageId, x => x.Count);

        // Oda: ad VE açıklama dolu olmalı (yalnızca ad "çevrildi" saymaz)
        var roomDone = await _context.RoomTranslations
            .Where(rt => rt.Room.IsActive
                && rt.Name != "" && rt.Name != null
                && rt.Description != null && rt.Description != "")
            .GroupBy(rt => rt.LanguageId)
            .Select(g => new { LanguageId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LanguageId, x => x.Count);

        var pageDone = await _context.PageTranslations
            .Where(pt => pt.Page.LegalDocument == null
                && pt.Title != null && pt.Title != ""
                && pt.Content != null && pt.Content != "")
            .GroupBy(pt => pt.LanguageId)
            .Select(g => new { LanguageId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LanguageId, x => x.Count);

        var settings = await _settingService.GetAllAsync();

        // İptal koşulları — geçmemiş aktif sezonlar (ad; Türkçe notu varsa not da) + Türkçesi
        // girilmişse genel not. Ad çevrilmemişse misafir genel etiket, not çevrilmemişse Türkçe not görür.
        var today = DateTime.Today;
        var seasons = await _context.CancellationPolicies
            .AsNoTracking()
            .Where(p => p.IsActive && p.EndDate >= today)
            .Select(p => new
            {
                HasNote = p.Note != null && p.Note != "",
                Translations = p.Translations.Select(t => new { t.LanguageId, t.Name, t.Note }).ToList()
            })
            .ToListAsync();
        var hasExtraNote = CancellationPolicySettings.ExtraNote(settings) != null;
        var totalCancellation = seasons.Count + (hasExtraNote ? 1 : 0);

        int CancellationDone(Core.Entities.Language language) =>
            seasons.Count(s => s.Translations.Any(t => t.LanguageId == language.Id
                && !string.IsNullOrWhiteSpace(t.Name)
                && (!s.HasNote || !string.IsNullOrWhiteSpace(t.Note))))
            + (hasExtraNote && !string.IsNullOrWhiteSpace(
                settings.GetValueOrDefault(CancellationPolicySettings.ExtraNoteKeyFor(language.Code))) ? 1 : 0);

        // Aktif fiyat planlarının adı. Çevrilmemişse misafir genel etiket görür (iade edilmez / özel fiyat).
        var planTranslations = await _context.RatePlans.AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => p.Translations.Where(t => t.Name != null && t.Name != "").Select(t => t.LanguageId).ToList())
            .ToListAsync();
        CoverageItem[] PlanItem(int languageId) => planTranslations.Count == 0 ? []
            : [new CoverageItem("Fiyat planları", languageId == 0 ? 0 : planTranslations.Count(l => l.Contains(languageId)), planTranslations.Count, Gate: true)];

        CoverageItem[] TypeItem(int done) => totalTypes == 0 ? [] : [new CoverageItem("Oda tipleri", done, totalTypes, Gate: true)];
        CoverageItem[] CancellationItem(int done) =>
            totalCancellation == 0 ? [] : [new CoverageItem("İptal koşulları", done, totalCancellation, Gate: true)];

        var result = new List<LanguageCoverage>();

        foreach (var language in languages)
        {
            if (language.IsDefault)
            {
                // Varsayılan dilde içerik zaten asıl alanlarda; ayrı çeviri kaydı aranmaz.
                result.Add(TranslationCoverage.ForDefaultLanguage(language.Code, language.Name,
                [
                    new CoverageItem("Arayüz metinleri", 0, totalUiKeys),
                    new CoverageItem("Oda metinleri", 0, totalRooms, Gate: true),
                    .. TypeItem(0),
                    new CoverageItem("İçerik sayfaları", 0, totalPages),
                    .. LegalItem(0),
                    .. CancellationItem(0),
                    .. PlanItem(0)
                ]) with { IsActive = SiteActive(language) });
                continue;
            }

            // Dilde çeviri metni varsa o gösterilir. Yoksa sayfanın Türkçe metni boşken misafir dilin taslağını görür
            // (LegalDrafts: EN/AR; GuestLegalDocuments.FillDraft ile aynı kural) — bu da "dolu" sayılır; Türkçe metin
            // girilmişse ya da dilin taslağı yoksa misafir Türkçe metin görür, eksik sayılır.
            var hasDraft = LegalDrafts.Has(language.Code);
            var legalDone = legalPages.Count(p => p.TranslatedLanguageIds.Contains(language.Id) || (hasDraft && !p.HasContent));

            result.Add(new LanguageCoverage(language.Code, language.Name, IsDefault: false,
            [
                new CoverageItem("Arayüz metinleri", uiDone.GetValueOrDefault(language.Id), totalUiKeys),
                new CoverageItem("Oda metinleri", roomDone.GetValueOrDefault(language.Id), totalRooms, Gate: true),
                .. TypeItem(typeDone.GetValueOrDefault(language.Id)),
                new CoverageItem("İçerik sayfaları", pageDone.GetValueOrDefault(language.Id), totalPages),
                .. LegalItem(legalDone),
                .. CancellationItem(CancellationDone(language)),
                .. PlanItem(language.Id)
            ]) { IsActive = SiteActive(language) });
        }

        return result;
    }
}
