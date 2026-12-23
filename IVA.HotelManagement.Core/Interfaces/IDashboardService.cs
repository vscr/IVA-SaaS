using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IDashboardService
{
    /// <summary>Günlük Bugün verisi; <paramref name="date"/> verilmezse sunucunun bugünü.</summary>
    Task<DashboardDto> GetDashboardDataAsync(DateTime? date = null);
}
