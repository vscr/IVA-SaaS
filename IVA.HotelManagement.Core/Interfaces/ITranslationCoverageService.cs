using IVA.HotelManagement.Core.Helpers;

namespace IVA.HotelManagement.Core.Interfaces;

public interface ITranslationCoverageService
{
    /// <summary>
    /// Aktif her dil için çeviri tamamlanma durumu: arayüz anahtarları, oda metinleri,
    /// içerik sayfaları ve yasal metinler.
    /// </summary>
    /// <param name="includeInactive">Pasif diller de (yayına almadan önce çeviri hazırlığı).</param>
    Task<List<LanguageCoverage>> GetCoverageAsync(bool includeInactive = false);
}
