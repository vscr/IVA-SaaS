using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Web.Models;

// Fiyat seçenekleri (23.11.2026'dan beri Fiyatlar sayfasının 3. bölümü, /Admin/Prices#secenekler): her seçenek tek satır
// (kısa açıklama + örnek tutar), düzenleme satırın altında açılır, yeni seçenek ayrı katlı bölümde. Kayıt reddedilirse girilen
// değerler ve hata yalnız ilgili formda gösterilir (Posted*, Error).
public sealed class RatePlanPageViewModel
{
    public List<RatePlanDto> Plans { get; init; } = new();
    public List<RatePlanTranslationInput> NewTranslations { get; init; } = new();

    /// <summary>Odaların Standart fiyatı kahvaltılı mı: hepsi aynıysa o değer, karışıksa ya da oda yoksa null.</summary>
    public bool? StandardIncludesBreakfast { get; init; }

    /// <summary>Planın örnek tutarı (plan kimliği → metin); hesaplanamayan planda yok.</summary>
    public Dictionary<int, string> Examples { get; init; } = new();

    /// <summary>Örnek tutarın oda tipi/odası ve gecelik fiyatı (Fiyatlar sayfasında ilk oda tipi): formun canlı önizlemesi.</summary>
    public string? ExampleName { get; init; }
    public decimal ExamplePrice { get; init; }

    /// <summary>Satırın kısa açıklaması: "%10 ucuz · iade edilmez · kahvaltı dahil".</summary>
    public string Short(RatePlanDto plan) => RatePlanSummary.Short(plan.AdjustmentPercent, plan.NonRefundable, plan.BoardType);

    /// <summary>Kanal yöneticisinde eşlenmiş aktif oda tipi sayısı (0 = bağlı değil ya da eşleme yok).</summary>
    public int ChannelRoomTypes { get; init; }

    /// <summary>Reddedilen gönderim: hangi form (0 = yeni plan), girilen değerler ve alan hatası.</summary>
    public int? PostedId { get; init; }
    public RatePlanDto? Posted { get; init; }
    public RatePlanValidation.Error? Error { get; init; }
    /// <summary>Reddedilen formda seçilen yön (cheaper/pricier/same); yüzde 0 iken de korunur.</summary>
    public string? PostedDirection { get; init; }

    /// <summary>Formun yön seçimi: reddedilen formda gönderilen, değilse yüzdenin işaretinden.</summary>
    public string Direction(int formId, RatePlanDto values) =>
        PostedId == formId && PostedDirection is "cheaper" or "pricier" or "same" ? PostedDirection!
            : values.AdjustmentPercent < 0 ? "cheaper" : values.AdjustmentPercent > 0 ? "pricier" : "same";

    public string Headline(RatePlanDto plan) =>
        RatePlanSummary.Headline(plan.AdjustmentPercent, plan.NonRefundable, plan.BoardType, StandardIncludesBreakfast);

    /// <summary>Formda gösterilecek değerler: reddedilen gönderimin formuysa girilenler, değilse kayıtlı plan.</summary>
    public RatePlanDto FormValues(RatePlanDto plan) => PostedId == plan.Id && Posted != null ? Posted : plan;

    /// <summary>Yeni plan formu: reddedilen gönderimse girilenler, değilse varsayılanlar (%10 indirim, iade edilmez, aktif).</summary>
    public RatePlanDto NewFormValues() => PostedId == 0 && Posted != null ? Posted
        : new RatePlanDto { AdjustmentPercent = -10, NonRefundable = true, IsActive = true, Translations = NewTranslations };

    public string? FieldError(int formId, string field) =>
        PostedId == formId && Error != null && Error.Field == field ? Error.Message : null;

    /// <summary>Alana bağlanamayan hata (ör. çeviri) formun altında.</summary>
    public string? FormError(int formId) =>
        PostedId == formId && Error != null
        && Error.Field is not (RatePlanValidation.Name or RatePlanValidation.Percent or RatePlanValidation.Board
            or RatePlanValidation.Note or nameof(RatePlanDto.SortOrder))
            ? Error.Message : null;
}

/// <summary>Seçenek formunun alanları (Views/Admin/Prices/_OptionFields.cshtml): yeni seçenek (FormId 0) ya da kayıtlı seçenek.</summary>
public sealed record RatePlanFormModel(RatePlanPageViewModel Page, int FormId, string Prefix, RatePlanDto Values);
