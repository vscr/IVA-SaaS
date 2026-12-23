using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Fiyat planı formunun kuralları (14.11.2026: servisten ayrıldı). Hata hangi alana aitse onun adıyla döner; panel hatayı
/// o alanın altında gösterir. 23.11.2026: metinler Fiyatlar sayfasının "seçenek" sözcüğüyle. Servis (<c>RatePlanService</c>) aynı denetimi kullanır.
/// </summary>
public static class RatePlanValidation
{
    public const string Name = nameof(RatePlanDto.Name);
    public const string Percent = nameof(RatePlanDto.AdjustmentPercent);
    public const string Board = nameof(RatePlanDto.BoardType);
    public const string Note = nameof(RatePlanDto.IncludesNote);
    public const string Translations = nameof(RatePlanDto.Translations);

    public sealed record Error(string Field, string Message);

    public static Error? Check(RatePlanDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name)) return new(Name, "Seçeneğe bir ad verin.");
        if (dto.Name.Trim().Length > 100) return new(Name, "Ad en fazla 100 karakter olabilir.");
        if (!RatePlanPricing.IsValidPercent(dto.AdjustmentPercent))
            return new(Percent, $"Yüzde {RatePlanPricing.MinPercent:0} ile +{RatePlanPricing.MaxPercent:0} arasında olmalı.");
        if (!BoardTypes.IsDefined(dto.BoardType)) return new(Board, "Geçersiz pansiyon tipi.");
        if (dto.IncludesNote is { } note && note.Trim().Length > 200)
            return new(Note, "\"Dahil olanlar\" notu en fazla 200 karakter olabilir.");
        if (dto.Translations.Any(t => t.IncludesNote is { } n && n.Trim().Length > 200))
            return new(Translations, "\"Dahil olanlar\" notunun çevirisi en fazla 200 karakter olabilir.");
        // Pansiyon tipi seçilen plan %0 ve iade edilir olabilir (ör. kahvaltının fiyata dahil olduğu seçenek).
        if (dto.AdjustmentPercent == 0 && !dto.NonRefundable && dto.BoardType == null)
            return new(Percent, "Seçenek Standart'tan farklı olmalı: fiyat farkı girin, öğün seçin ya da \"İptal yok, tamamı ödenir\"i açın.");
        return null;
    }
}
