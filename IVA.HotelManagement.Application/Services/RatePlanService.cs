using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Heritage: fiyat planları. Plan Standart fiyattan yüzdeyle türetilir (RatePlanPricing) ve yalnız iptal kuralını
// farklılaştırır (sezon koşulu ya da iade edilmez). Planlar ve çevirileri tenant kapsamlıdır (sorgu filtresi).
// Rezervasyona adıyla dondurulur: planı değiştirmek/silmek mevcut rezervasyonları etkilemez. "OTA'da sat" işaretli plan
// Channex'te oda tipi başına ayrı bir rate plan olarak satılır (docs/RATE_PLAN_BOARD_TYPES.md §9).
public class RatePlanService : IRatePlanService
{
    private readonly ApplicationDbContext _context;
    private readonly ITranslator _translator;

    public RatePlanService(ApplicationDbContext context, ITranslator translator)
    {
        _context = context;
        _translator = translator;
    }

    public async Task<List<RatePlanDto>> GetAllAsync()
    {
        var entities = await _context.RatePlans.AsNoTracking()
            .Include(p => p.Translations)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Id)
            .ToListAsync();
        var languages = await TranslationLanguagesAsync();
        var rooms = await _context.Rooms.AsNoTracking().Where(r => r.IsActive)
            .Select(r => r.PriceIncludesBreakfast).ToListAsync();
        return entities.Select(e => new RatePlanDto
        {
            Id = e.Id,
            Name = e.Name,
            AdjustmentPercent = e.AdjustmentPercent,
            NonRefundable = e.NonRefundable,
            IsActive = e.IsActive,
            SortOrder = e.SortOrder,
            SellOnChannels = e.SellOnChannels,
            BoardType = e.BoardType,
            IncludesNote = e.IncludesNote,
            Warnings = Warnings(e, entities, rooms),
            Translations = languages.Select(l =>
            {
                var t = e.Translations.FirstOrDefault(x => x.LanguageId == l.Id);
                return new RatePlanTranslationInput
                {
                    LangCode = l.Code,
                    LangName = l.IsActive ? l.Name : l.Name + " (pasif)",
                    Name = t?.Name,
                    IncludesNote = t?.IncludesNote
                };
            }).ToList()
        }).ToList();
    }

    // Kaydı engellemeyen panel uyarıları (docs/RATE_PLAN_BOARD_TYPES.md §6.1).
    private static List<string> Warnings(RatePlan plan, List<RatePlan> all, List<bool> activeRoomsIncludeBreakfast)
    {
        var warnings = new List<string>();
        var hidden = activeRoomsIncludeBreakfast.Count(b => BoardTypes.HiddenForRoom(plan.BoardType, plan.AdjustmentPercent, plan.NonRefundable, b));
        if (hidden > 0)
            warnings.Add($"Standart fiyatı zaten {BoardTypes.TurkishName(plan.BoardType!.Value)} olan {hidden} odada bu plan gösterilmez (aynı öğün daha pahalı olurdu).");
        if (all.Any(o => o.Id != plan.Id && o.BoardType == plan.BoardType && o.AdjustmentPercent == plan.AdjustmentPercent
                         && o.NonRefundable == plan.NonRefundable))
            warnings.Add("Aynı pansiyon tipi, yüzde ve iade koşuluyla başka bir plan da var; misafir iki aynı seçenek görür.");
        return warnings;
    }

    public async Task<List<RatePlanTranslationInput>> EmptyTranslationsAsync() =>
        (await TranslationLanguagesAsync()).Select(l => new RatePlanTranslationInput
        {
            LangCode = l.Code,
            LangName = l.IsActive ? l.Name : l.Name + " (pasif)"
        }).ToList();

    public async Task<(bool Success, string? Error)> CreateAsync(RatePlanDto dto)
    {
        var error = Validate(dto);
        if (error != null) return (false, error);

        var entity = new RatePlan { CreatedAt = DateTime.UtcNow };
        Apply(entity, dto);
        await ApplyTranslationsAsync(entity, dto.Translations);
        _context.RatePlans.Add(entity);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(RatePlanDto dto)
    {
        var entity = await _context.RatePlans.Include(p => p.Translations).FirstOrDefaultAsync(p => p.Id == dto.Id);
        if (entity == null) return (false, "Plan bulunamadı.");
        var error = Validate(dto);
        if (error != null) return (false, error);

        Apply(entity, dto);
        entity.UpdatedAt = DateTime.UtcNow;
        await ApplyTranslationsAsync(entity, dto.Translations);
        await _context.SaveChangesAsync();
        return (true, null);
    }

    // ⚠️ Silmek MEVCUT REZERVASYONLARI ETKİLEMEZ: plan adı ve koşulu rezervasyona dondurulmuştur.
    public async Task<bool> DeleteAsync(int id)
    {
        var entity = await _context.RatePlans.FirstOrDefaultAsync(p => p.Id == id);
        if (entity == null) return false;
        _context.RatePlans.Remove(entity);
        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<List<ActiveRatePlan>> GetActiveAsync()
    {
        var plans = await RatePlanOffers.OrderedActive(_context.RatePlans.AsNoTracking())
            .Select(p => new { p.Id, p.Name, p.AdjustmentPercent, p.NonRefundable, p.BoardType, p.IncludesNote })
            .ToListAsync();
        if (plans.Count == 0) return new List<ActiveRatePlan>();

        var lang = _translator.Lang;
        var isDefaultLang = await _context.Languages.AsNoTracking().AnyAsync(l => l.IsDefault && l.Code == lang);
        var translated = isDefaultLang
            ? new Dictionary<int, (string? Name, string? Note)>()
            : await _context.RatePlanTranslations.AsNoTracking()
                .Where(t => t.Language.Code == lang)
                .ToDictionaryAsync(t => t.RatePlanId, t => (Name: t.Name, Note: t.IncludesNote));

        return plans.Select(p =>
        {
            // Çevrilmemiş ad yabancı dilde Türkçe görünmesin: pansiyon tipi varsa pansiyon adı (iade edilmezse ekli),
            // yoksa genel etiket (iade edilmez / özel fiyat).
            var t = translated.GetValueOrDefault(p.Id);
            var display = isDefaultLang ? p.Name
                : t.Name is { Length: > 0 } name ? name
                : p.BoardType is { } board
                    ? _translator[BoardTypes.NameKey(board)] + (p.NonRefundable ? " · " + _translator["rateplan.non_refundable_badge"] : "")
                : _translator[p.NonRefundable ? "rateplan.generic_non_refundable" : "rateplan.generic"];
            // Not çevrilmemişse yabancı dilde Türkçe not gösterilmez (pansiyon açıklaması yeterli).
            var note = isDefaultLang ? p.IncludesNote : t.Note;
            return new ActiveRatePlan(p.Id, p.Name, display, p.AdjustmentPercent, p.NonRefundable, p.BoardType,
                string.IsNullOrWhiteSpace(note) ? null : note);
        }).ToList();
    }

    public async Task<ActiveRatePlan?> FindActiveAsync(int id) =>
        (await GetActiveAsync()).FirstOrDefault(p => p.Id == id);

    private static void Apply(RatePlan entity, RatePlanDto dto)
    {
        entity.Name = dto.Name.Trim();
        entity.AdjustmentPercent = Math.Round(dto.AdjustmentPercent, 2);
        entity.NonRefundable = dto.NonRefundable;
        entity.IsActive = dto.IsActive;
        entity.SortOrder = dto.SortOrder;
        // Kayıt aynı SaveChanges içinde dayanıklı Channex bildirimi üretir (ChannexChangeCapture). İşaret kalkınca uzak plan
        // silinmez, bütün takvimde satışa kapatılır (stop_sell).
        entity.SellOnChannels = dto.SellOnChannels;
        entity.BoardType = dto.BoardType;
        entity.IncludesNote = string.IsNullOrWhiteSpace(dto.IncludesNote) ? null : dto.IncludesNote.Trim();
    }

    // Kurallar RatePlanValidation'da: panel aynı denetimle hatayı ilgili alanın altında gösterir.
    private static string? Validate(RatePlanDto dto) => RatePlanValidation.Check(dto)?.Message;

    // Varsayılan dilin adı planın kendi alanında; çeviri diğer diller için (pasifler dahil — dil açılmadan önce hazırlanabilsin).
    private Task<List<Language>> TranslationLanguagesAsync() =>
        _context.Languages.AsNoTracking().Where(l => !l.IsDefault).OrderBy(l => l.DisplayOrder).ToListAsync();

    // Boş ad ve boş not = satır silinir; bilinmeyen dil kodu yok sayılır.
    private async Task ApplyTranslationsAsync(RatePlan entity, List<RatePlanTranslationInput> inputs)
    {
        var languages = await TranslationLanguagesAsync();
        foreach (var input in inputs)
        {
            var language = languages.FirstOrDefault(l => string.Equals(l.Code, input.LangCode, StringComparison.OrdinalIgnoreCase));
            if (language == null) continue;
            var name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim();
            if (name is { Length: > 100 }) name = name[..100];
            var note = string.IsNullOrWhiteSpace(input.IncludesNote) ? null : input.IncludesNote.Trim();
            var existing = entity.Translations.FirstOrDefault(t => t.LanguageId == language.Id);
            if (name == null && note == null)
            {
                if (existing != null) _context.RatePlanTranslations.Remove(existing);
                continue;
            }
            if (existing == null)
            {
                existing = new RatePlanTranslation { LanguageId = language.Id };
                entity.Translations.Add(existing);
            }
            existing.Name = name;
            existing.IncludesNote = note;
            existing.UpdatedAt = DateTime.UtcNow;
        }
    }
}
