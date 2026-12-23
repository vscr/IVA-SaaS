using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IDashboardApprovalService
{
    Task<DashboardApprovalDto?> PreviewAsync(int id);
    Task<(bool Success, string? Error)> ApproveAsync(int id, string version);

    /// <summary>Acente A-0: liste sayfası (Bekleyen Acente Onayları) her kart için sayfa açıldığındaki sürümü taşır.</summary>
    Task<IReadOnlyDictionary<int, string>> VersionsAsync(IEnumerable<int> ids);

    /// <summary>Acente A-0: yalnız acente talebini (<c>AgencyId</c> dolu) sürüm kontrollü onaylar; diğer kayıt reddedilir.</summary>
    Task<(bool Success, string? Error)> ApproveAgencyRequestAsync(int id, string version);
}
