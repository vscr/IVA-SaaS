using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IReportService
{
    Task<ReportDto> GetReportAsync(int? year, int? roomId);
}