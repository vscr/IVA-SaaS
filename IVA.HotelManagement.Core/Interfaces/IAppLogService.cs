using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IAppLogService
{
    Task<PagedResult<AppLogListDto>> GetFilteredAsync(AppLogFilterDto filter);

    /// <summary>Filtre/seviye dropdown'u için DB'de mevcut Level değerleri</summary>
    Task<List<string>> GetDistinctLevelsAsync();

    Task<(bool Success, string? Error)> DeleteAsync(int id);

    Task<(bool Success, string? Error, int DeletedCount)> DeleteManyAsync(List<int> ids);

    /// <summary>Aktif filtreye uyan TÜM kayıtları siler (sayfalama sınırı yok)</summary>
    Task<(bool Success, string? Error, int DeletedCount)> DeleteAllFilteredAsync(AppLogFilterDto filter);
}