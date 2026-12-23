using System.Globalization;
using System.Text;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

// Heritage: sezon bazlı iptal/ön ödeme koşulu. Sezonlar ve çevirileri tenant kapsamlıdır (sorgu filtresi);
// otel geneli değerler (varsayılan, grup, no-show, ek not) tenant site ayarlarındadır.
// Sistem tazminat HESAPLAMAZ: koşulu çözer, gösterir ve rezervasyon anında dondurur.
public class CancellationPolicyService : ICancellationPolicyService
{
    private readonly ApplicationDbContext _context;
    private readonly ISiteSettingService _settingService;
    private readonly IRoomPricingService _pricingService;
    private readonly ITranslator _translator;

    public CancellationPolicyService(
        ApplicationDbContext context,
        ISiteSettingService settingService,
        IRoomPricingService pricingService,
        ITranslator translator)
    {
        _context = context;
        _settingService = settingService;
        _pricingService = pricingService;
        _translator = translator;
    }

    // ===== SEZONLAR =====

    public async Task<List<CancellationPolicyDto>> GetAllAsync()
    {
        var entities = await _context.CancellationPolicies
            .AsNoTracking()
            .Include(p => p.Translations)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.StartDate)
            .ToListAsync();
        var languages = await TranslationLanguagesAsync();

        return entities.Select(e => WithTranslations(ToDto(e), e, languages)).ToList();
    }

    public async Task<CancellationPolicyDto?> GetByIdAsync(int id)
    {
        var entity = await _context.CancellationPolicies.AsNoTracking()
            .Include(p => p.Translations)
            .FirstOrDefaultAsync(p => p.Id == id);
        return entity == null ? null : WithTranslations(ToDto(entity), entity, await TranslationLanguagesAsync());
    }

    // Varsayılan dilin metni sezonun kendi alanlarında; çeviri diğer diller için (pasifler dahil — dil
    // açılmadan önce hazırlanabilsin).
    private Task<List<Language>> TranslationLanguagesAsync() =>
        _context.Languages.AsNoTracking()
            .Where(l => !l.IsDefault)
            .OrderBy(l => l.DisplayOrder)
            .ToListAsync();

    private static CancellationPolicyDto WithTranslations(CancellationPolicyDto dto, CancellationPolicy entity, List<Language> languages)
    {
        dto.Translations = languages.Select(l =>
        {
            var t = entity.Translations.FirstOrDefault(x => x.LanguageId == l.Id);
            return new CancellationPolicyTranslationInput
            {
                LangCode = l.Code,
                LangName = l.IsActive ? l.Name : l.Name + " (pasif)",
                Name = t?.Name,
                Note = t?.Note
            };
        }).ToList();
        return dto;
    }

    // Formdan gelen çeviriler: boş ad ve not = satır silinir. Bilinmeyen dil kodu yok sayılır.
    private async Task ApplyTranslationsAsync(CancellationPolicy entity, List<CancellationPolicyTranslationInput> inputs)
    {
        var languages = await TranslationLanguagesAsync();
        foreach (var input in inputs)
        {
            var language = languages.FirstOrDefault(l => string.Equals(l.Code, input.LangCode, StringComparison.OrdinalIgnoreCase));
            if (language == null) continue;

            var name = Trimmed(input.Name, 100);
            var note = Trimmed(input.Note, 500);
            var existing = entity.Translations.FirstOrDefault(t => t.LanguageId == language.Id);
            if (name == null && note == null)
            {
                if (existing != null) _context.CancellationPolicyTranslations.Remove(existing);
                continue;
            }
            if (existing == null)
            {
                existing = new CancellationPolicyTranslation { LanguageId = language.Id };
                entity.Translations.Add(existing);
            }
            existing.Name = name;
            existing.Note = note;
            existing.UpdatedAt = DateTime.UtcNow;
        }
    }

    private static string? Trimmed(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Length > max ? v[..max] : v;
    }

    public async Task<(bool Success, string? Error)> CreateAsync(CancellationPolicyDto dto)
    {
        var error = Validate(dto);
        if (error != null)
            return (false, error);

        var entity = new CancellationPolicy { CreatedAt = DateTime.UtcNow };
        Apply(entity, dto);
        await ApplyTranslationsAsync(entity, dto.Translations);
        _context.CancellationPolicies.Add(entity);

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAsync(CancellationPolicyDto dto)
    {
        var entity = await _context.CancellationPolicies
            .Include(p => p.Translations)
            .FirstOrDefaultAsync(p => p.Id == dto.Id);
        if (entity == null)
            return (false, "Koşul bulunamadı.");

        var error = Validate(dto);
        if (error != null)
            return (false, error);

        Apply(entity, dto);
        entity.UpdatedAt = DateTime.UtcNow;
        await ApplyTranslationsAsync(entity, dto.Translations);

        await _context.SaveChangesAsync();
        return (true, null);
    }

    private static void Apply(CancellationPolicy entity, CancellationPolicyDto dto)
    {
        entity.Name = Trimmed(dto.Name, 100)!;
        entity.StartDate = dto.StartDate.Date;
        entity.EndDate = dto.EndDate.Date;
        entity.FreeCancellationDays = Math.Max(dto.FreeCancellationDays, 0);
        entity.PrepaymentNights = Math.Max(dto.PrepaymentNights, 0);
        entity.Note = Trimmed(dto.Note, 500);
        entity.IsActive = dto.IsActive;
        entity.SortOrder = dto.SortOrder;
    }

    // Sezonu silmek MEVCUT REZERVASYONLARI ETKİLEMEZ: koşul rezervasyona metin olarak dondurulmuştur.
    public async Task<bool> DeleteAsync(int id)
    {
        var entity = await _context.CancellationPolicies.FirstOrDefaultAsync(p => p.Id == id);
        if (entity == null)
            return false;

        _context.CancellationPolicies.Remove(entity);
        await _context.SaveChangesAsync();
        return true;
    }

    private static string? Validate(CancellationPolicyDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            return "Koşul adı zorunlu.";

        if (dto.StartDate == default || dto.EndDate == default)
            return "Başlangıç ve bitiş tarihi zorunlu.";

        if (dto.EndDate.Date < dto.StartDate.Date)
            return "Bitiş tarihi başlangıçtan önce olamaz.";

        if (dto.FreeCancellationDays > 365)
            return "Ücretsiz iptal süresi en fazla 365 gün olabilir.";

        if (dto.PrepaymentNights > 30)
            return "Ön ödeme en fazla 30 gece olabilir.";

        return null;
    }

    // ===== OTEL GENELİ AYARLAR =====

    public async Task<CancellationPolicyGeneralDto> GetGeneralAsync()
    {
        var settings = await _settingService.GetAllAsync();
        var group = CancellationPolicySettings.Group(settings);

        return new CancellationPolicyGeneralDto
        {
            DefaultFreeDays = CancellationPolicySettings.DefaultFreeDays(settings),
            DefaultPrepaymentNights = CancellationPolicySettings.DefaultPrepaymentNights(settings),
            GroupThreshold = group.Threshold,
            GroupFreeDays = group.FreeCancellationDays,
            GroupPartialDays = group.PartialRefundDays,
            GroupCompensationText = group.CompensationText,
            NoShowMaxNights = group.NoShowMaxNights,
            ExtraNote = CancellationPolicySettings.ExtraNote(settings),
            ExtraNoteTranslations = (await TranslationLanguagesAsync()).Select(l => new CancellationPolicyTranslationInput
            {
                LangCode = l.Code,
                LangName = l.IsActive ? l.Name : l.Name + " (pasif)",
                Note = settings.GetValueOrDefault(CancellationPolicySettings.ExtraNoteKeyFor(l.Code))
            }).ToList()
        };
    }

    public async Task SaveGeneralAsync(CancellationPolicyGeneralDto dto)
    {
        await _settingService.SetValueAsync(
            CancellationPolicySettings.DefaultFreeDaysKey, Clamp(dto.DefaultFreeDays, 0, 365));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.DefaultPrepaymentNightsKey, Clamp(dto.DefaultPrepaymentNights, 0, 30));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.GroupThresholdKey, Clamp(dto.GroupThreshold, 0, 200));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.GroupFreeDaysKey, Clamp(dto.GroupFreeDays, 0, 365));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.GroupPartialDaysKey, Clamp(dto.GroupPartialDays, 0, 365));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.GroupCompensationKey, Trimmed(dto.GroupCompensationText, 60) ?? "");
        await _settingService.SetValueAsync(
            CancellationPolicySettings.NoShowMaxNightsKey, Clamp(dto.NoShowMaxNights, 0, 30));
        await _settingService.SetValueAsync(
            CancellationPolicySettings.ExtraNoteKey, Trimmed(dto.ExtraNote, 500) ?? "");

        // Notun dil karşılıkları; yalnız tanımlı diller (anahtar formdan uydurulamaz).
        var languages = await TranslationLanguagesAsync();
        foreach (var input in dto.ExtraNoteTranslations)
        {
            var language = languages.FirstOrDefault(l => string.Equals(l.Code, input.LangCode, StringComparison.OrdinalIgnoreCase));
            if (language == null) continue;
            await _settingService.SetValueAsync(
                CancellationPolicySettings.ExtraNoteKeyFor(language.Code), Trimmed(input.Note, 500) ?? "");
        }
    }

    private static string Clamp(int value, int min, int max) =>
        Math.Clamp(value, min, max).ToString(CultureInfo.InvariantCulture);

    // ===== ÇÖZÜMLEME =====

    public async Task<ResolvedCancellationPolicyDto> ResolveAsync(
        DateTime checkInDate, int guestCount, DateTime? checkOutDate = null, int? roomId = null, int? pricingGuestCount = null,
        IReadOnlyList<int>? childAges = null)
    {
        var settings = await _settingService.GetAllAsync();
        var group = CancellationPolicySettings.Group(settings);

        var seasons = await _context.CancellationPolicies
            .AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => new CancellationSeason(
                p.Id, p.Name, p.StartDate, p.EndDate,
                p.FreeCancellationDays, p.PrepaymentNights, p.Note, p.SortOrder))
            .ToListAsync();
        var lang = _translator.Lang;

        var outcome = CancellationPolicyResolver.Resolve(
            seasons, checkInDate, guestCount, group,
            CancellationPolicySettings.DefaultFreeDays(settings),
            CancellationPolicySettings.DefaultPrepaymentNights(settings));

        var totalNights = checkOutDate.HasValue
            ? (checkOutDate.Value.Date - checkInDate.Date).Days
            : 0;
        var effectiveNights = CancellationPolicyResolver.EffectivePrepaymentNights(
            outcome.PrepaymentNights, totalNights);

        // Misafire gösterilen sezon adı ve notu istek dilinde. Ad çevrilmemişse genel etiket (Türkçe ad yabancı
        // dilde görünmesin), not çevrilmemişse Türkçe not (koşul bilgisi gizlenmez).
        var displayName = LocalizedName(outcome.Name);
        var seasonNote = outcome.Note;
        if (outcome.SeasonId is int seasonId && !outcome.IsGroup)
        {
            var isDefaultLang = await _context.Languages.AsNoTracking()
                .AnyAsync(l => l.IsDefault && l.Code == lang);
            if (!isDefaultLang)
            {
                var translation = await _context.CancellationPolicyTranslations.AsNoTracking()
                    .Where(t => t.CancellationPolicyId == seasonId && t.Language.Code == lang)
                    .Select(t => new { t.Name, t.Note })
                    .FirstOrDefaultAsync();
                displayName = string.IsNullOrWhiteSpace(translation?.Name) ? _translator["policy.name_season"] : translation.Name;
                if (!string.IsNullOrWhiteSpace(translation?.Note)) seasonNote = translation.Note;
            }
        }

        var dto = new ResolvedCancellationPolicyDto
        {
            PolicyName = outcome.Name,
            DisplayName = displayName,
            FreeCancellationDays = outcome.FreeCancellationDays,
            FreeCancellationUntil = outcome.FreeCancellationUntil,
            FreeCancellationAlreadyPassed = outcome.FreeCancellationAlreadyPassed(DateTime.Today),
            IsGroup = outcome.IsGroup,
            PrepaymentNights = outcome.PrepaymentNights,
            EffectivePrepaymentNights = effectiveNights,
            SeasonNote = seasonNote,
            ExtraNote = CancellationPolicySettings.ExtraNote(settings, lang),
            GroupThreshold = group.Threshold,
            GroupFreeDays = group.FreeCancellationDays,
            GroupPartialDays = group.PartialRefundDays,
            GroupCompensationText = group.CompensationText,
            NoShowMaxNights = group.NoShowMaxNights
        };

        // Ön ödeme tutarı: ilk N gecenin GERÇEK fiyatı (sezon fiyatı gecelere eşit dağılmadığı için ortalama
        // yanıltıcı olurdu). Ek hizmetler hariç; çocuk ücreti o gecelerin konaklama bedelinin parçasıdır, dahil.
        if (roomId.HasValue && effectiveNights > 0)
        {
            var amount = await _pricingService.CalculateTotalPriceAsync(
                roomId.Value, checkInDate.Date, checkInDate.Date.AddDays(effectiveNights), pricingGuestCount ?? guestCount);
            if (childAges is { Count: > 0 })
            {
                var extraGuestPrice = await _context.Rooms.AsNoTracking()
                    .Where(r => r.Id == roomId.Value)
                    .Select(r => r.ExtraGuestPrice)
                    .FirstOrDefaultAsync();
                amount += ChildPolicy.FromSettings(settings).Fee(childAges, extraGuestPrice, effectiveNights);
            }
            dto.PrepaymentAmount = amount;
        }

        return dto;
    }

    // ===== METİN =====

    // Oda detayında tarih seçilmeden önce: somut tarih YOK (tarih seçilince ResolveAsync). Bugünden sonra biten aktif
    // sezon varsa koşul tarihe göre değişir; yoksa varsayılan koşul gün sayısıyla. Grup kuralı kişi sayısına bağlı
    // olduğu için burada yazılmaz; seçilen konaklamanın koşulunda görünür.
    public async Task<string> BuildGeneralSummaryAsync()
    {
        var today = DateTime.Today;
        if (await _context.CancellationPolicies.AsNoTracking().AnyAsync(p => p.IsActive && p.EndDate >= today))
            return _translator["rooms.cancellation_varies"];

        var settings = await _settingService.GetAllAsync();
        var freeDays = CancellationPolicySettings.DefaultFreeDays(settings);
        var prepaymentNights = CancellationPolicySettings.DefaultPrepaymentNights(settings);
        var group = CancellationPolicySettings.Group(settings);

        var sb = new StringBuilder();
        sb.Append(_translator["policy.name_default"]).Append(": ");
        sb.AppendLine(freeDays == 0
            ? _translator["policy.free_until_checkin"]
            : FormatOr("policy.free_days_before", "Girişten {0} gün öncesine kadar ücretsiz iptal.", freeDays));
        if (prepaymentNights > 0)
            sb.AppendLine(Format("policy.prepayment", prepaymentNights));
        if (group.NoShowMaxNights > 0)
            sb.AppendLine(Format("policy.noshow", group.NoShowMaxNights));
        var extraNote = CancellationPolicySettings.ExtraNote(settings, _translator.Lang);
        if (!string.IsNullOrWhiteSpace(extraNote))
            sb.AppendLine(extraNote);
        return sb.ToString().Replace("\r\n", "\n").TrimEnd();
    }

    // Yeni anahtar henüz otelin çevirilerine eklenmemişse Türkçe metin (anahtar "[...]" olarak görünmez).
    private string FormatOr(string key, string turkish, params object[] args)
    {
        var template = _translator[key];
        if (string.IsNullOrWhiteSpace(template) || template == $"[{key}]" || !template.Contains('{')) template = turkish;
        try { return string.Format(DisplayCulture.For(_translator.Lang), template, args); }
        catch (FormatException) { return string.Format(DisplayCulture.For(_translator.Lang), turkish, args); }
    }

    // Metin misafirin dilinde üretilir ve rezervasyona o haliyle donar — "misafire ne söylendi" kaydı budur.
    // Panelde tarih/gece/tutar ayrıca yapısal alanlarda durduğu için yönetici metni okuyamasa da koşulu görür.
    public string BuildSummaryText(ResolvedCancellationPolicyDto policy)
    {
        var culture = DisplayCulture.For(_translator.Lang);
        var sb = new StringBuilder();

        sb.Append(string.IsNullOrWhiteSpace(policy.DisplayName) ? LocalizedName(policy.PolicyName) : policy.DisplayName).Append(": ");

        if (policy.FreeCancellationAlreadyPassed)
        {
            sb.AppendLine(Format("policy.no_free", policy.FreeCancellationDays));
        }
        else if (policy.FreeCancellationDays == 0)
        {
            sb.AppendLine(_translator["policy.free_until_checkin"]);
        }
        else
        {
            sb.AppendLine(Format("policy.free_until",
                policy.FreeCancellationDays,
                policy.FreeCancellationUntil.ToString("d MMMM yyyy", culture)));
        }

        if (policy.EffectivePrepaymentNights > 0)
        {
            sb.AppendLine(policy.PrepaymentAmount.HasValue
                ? Format("policy.prepayment_amount",
                    policy.EffectivePrepaymentNights,
                    $"{_translator["common.currency_symbol"]}{MoneyFormat.Display(policy.PrepaymentAmount.Value)}")
                : Format("policy.prepayment", policy.EffectivePrepaymentNights));
        }

        if (policy.IsGroup)
        {
            // Tazminat oranı METİN olarak yazılır; sistem tutar hesaplamaz.
            sb.Append(Format("policy.group", policy.GroupThreshold));

            if (policy.GroupPartialDays > 0 && !string.IsNullOrWhiteSpace(policy.GroupCompensationText))
                sb.Append(' ').Append(Format("policy.group_compensation",
                    policy.GroupPartialDays, policy.GroupCompensationText));

            sb.AppendLine();
        }

        if (policy.NoShowMaxNights > 0)
            sb.AppendLine(Format("policy.noshow", policy.NoShowMaxNights));

        // Otelin kendi yazdığı notlar: panelde dil karşılığı girildiyse o dilde, yoksa Türkçe.
        if (!string.IsNullOrWhiteSpace(policy.SeasonNote))
            sb.AppendLine(policy.SeasonNote);

        if (!string.IsNullOrWhiteSpace(policy.ExtraNote))
            sb.AppendLine(policy.ExtraNote);

        // Satır ayracı her yerde "\n": metin JSON'a, view'a ve DB'ye aynı şekilde gider.
        return sb.ToString().Replace("\r\n", "\n").TrimEnd();
    }

    // Heritage: iade edilmez planda sezon koşulu yerine plan koşulu yazılır (ücretsiz iptal yok, ön ödeme konaklamanın
    // tamamı); diğer planlarda plan adı satırı + sezon koşulu. Otelin ek notu her durumda kalır.
    public string BuildSummaryText(ResolvedCancellationPolicyDto policy, ActiveRatePlan? plan)
    {
        if (plan == null) return BuildSummaryText(policy);
        // Pansiyon tipi seçili planda öğün kapsamı adın yanında (docs/RATE_PLAN_BOARD_TYPES.md §5.1).
        var planText = plan.Board is { } board
            ? $"{plan.DisplayName} ({_translator[BoardTypes.DescriptionKey(board)]})"
            : plan.DisplayName;
        if (!plan.NonRefundable)
            return Format("rateplan.line", planText) + "\n" + BuildSummaryText(policy);

        var culture = DisplayCulture.For(_translator.Lang);
        var sb = new StringBuilder();
        sb.Append(planText).Append(": ").AppendLine(_translator["policy.non_refundable"]);
        if (policy.PrepaymentAmount is decimal amount && amount > 0)
            sb.AppendLine(Format("policy.prepayment_full", $"{_translator["common.currency_symbol"]}{MoneyFormat.Display(amount)}"));
        if (!string.IsNullOrWhiteSpace(policy.ExtraNote))
            sb.AppendLine(policy.ExtraNote);
        return sb.ToString().Replace("\r\n", "\n").TrimEnd();
    }

    // Varsayılan/grup adları çeviriden gelir; sezon adı ResolveAsync'te sezon çevirisinden.
    private string LocalizedName(string name) => name switch
    {
        CancellationPolicyResolver.DefaultPolicyName => _translator["policy.name_default"],
        CancellationPolicyResolver.GroupPolicyName => _translator["policy.name_group"],
        _ => name
    };

    private string Format(string key, params object[] args)
    {
        var template = _translator[key];

        // Çeviri henüz eklenmemişse ham anahtar döner; yer tutucu yoksa string.Format patlamasın.
        if (string.IsNullOrWhiteSpace(template) || !template.Contains('{'))
            return template;

        try
        {
            return string.Format(DisplayCulture.For(_translator.Lang), template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    private static CancellationPolicyDto ToDto(CancellationPolicy p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        StartDate = p.StartDate,
        EndDate = p.EndDate,
        FreeCancellationDays = p.FreeCancellationDays,
        PrepaymentNights = p.PrepaymentNights,
        Note = p.Note,
        IsActive = p.IsActive,
        SortOrder = p.SortOrder
    };
}
