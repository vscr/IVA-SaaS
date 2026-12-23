using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IReservationExcelExportService
{
    /// <summary>Verilen filtreye uyan TÜM rezervasyonları (sayfalama olmadan) Excel'e aktarır.</summary>
    Task<byte[]> ExportToExcelAsync(ReservationFilterDto filter);
}
