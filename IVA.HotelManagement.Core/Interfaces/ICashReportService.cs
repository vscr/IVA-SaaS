using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>Heritage kasa raporu (Faz 6.2) (Bugün sayfasındaki kutu, Kasa sayfası, Excel).</summary>
public interface ICashReportService
{
    /// <summary>En uzun aralık; daha uzunu başlangıçtan itibaren kısaltılır.</summary>
    const int MaxDays = 366;

    /// <param name="includeEntries">false: yalnız özet (Bugün sayfası).</param>
    Task<CashReportDto> GetAsync(DateTime from, DateTime to, bool includeEntries = true);

    Task<byte[]> ExportToExcelAsync(DateTime from, DateTime to);
}
