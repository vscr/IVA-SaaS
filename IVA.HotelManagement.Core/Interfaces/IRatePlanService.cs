using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage: fiyat planları (Standart fiyattan yüzdeyle türetilir, iptal kuralını farklılaştırır).</summary>
public interface IRatePlanService
{
    Task<List<RatePlanDto>> GetAllAsync();
    /// <summary>Yeni plan formu için boş çeviri satırları (varsayılan dil dışındaki diller).</summary>
    Task<List<RatePlanTranslationInput>> EmptyTranslationsAsync();
    Task<(bool Success, string? Error)> CreateAsync(RatePlanDto dto);
    Task<(bool Success, string? Error)> UpdateAsync(RatePlanDto dto);
    Task<bool> DeleteAsync(int id);

    /// <summary>Aktif planlar, sıra numarasıyla; ad istek dilinde.</summary>
    Task<List<ActiveRatePlan>> GetActiveAsync();

    /// <summary>Aktif plan; yoksa ya da pasifse null.</summary>
    Task<ActiveRatePlan?> FindActiveAsync(int id);
}
