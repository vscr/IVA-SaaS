using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IAgencyService
{
    // Admin CRUD
    Task<List<AgencyDto>> GetAllAsync();
    Task<AgencyDto?> GetByIdAsync(int id);
    Task<(bool Success, string? Error)> CreateAsync(AgencyCreateDto dto);
    Task<(bool Success, string? Error)> UpdateAsync(int id, AgencyCreateDto dto);
    Task<(bool Success, string? Error)> DeleteAsync(int id);

    // Oda fiyatı yönetimi
    Task<(bool Success, string? Error)> SetRoomPriceAsync(int agencyId, int roomId, decimal price);
    Task<(bool Success, string? Error)> RemoveRoomPriceAsync(int agencyId, int roomId);

    // Acente girişi — hangi AgencyUser'ın giriş yaptığını da döner (Notes'a yazmak için)
    Task<(AgencyDto? Agency, AgencyUserDto? User)> LoginAsync(string phone, string password);
    Task<AgencyUserDto?> ValidateSessionAsync(int agencyId, int userId, string securityStamp);
    Task<(bool Success, string? Error)> SetPasswordAsync(int agencyId, int userId, string password);
    Task<bool> RevokeSessionsAsync(int agencyId, int userId);

    // Acente rezervasyon
    Task<(bool Success, string? Error, int? ReservationId, bool AutoConfirmed)> CreateReservationAsync(
        int agencyId, AgencyReservationCreateDto dto, string? agentName, string? agentPhone);
    Task<List<AgencyReservationListDto>> GetReservationsAsync(int agencyId, bool includeCancelled = false);
    Task<(bool Success, string? Error)> CancelReservationAsync(int agencyId, int reservationId);
    Task<(bool Success, string? Error, bool AutoConfirmed)> UpdateReservationAsync(int agencyId, int reservationId, AgencyReservationUpdateDto dto);

    // Fiyat hesaplama
    Task<AgencyPriceQuote> CalculatePriceAsync(int agencyId, int roomId, DateTime checkIn, DateTime checkOut, int guestCount, int? ratePlanId);
    Task<(bool Success, string? Error)> AddUserAsync(int agencyId, AgencyUserCreateDto dto);
    Task<(bool Success, string? Error)> RemoveUserAsync(int userId);

    // Acente A-a: paneldeki tek "Acenteler" sayfası (liste özeti, onay bekleyen talepler, çekmece, ekstre).
    /// <summary>Acente ve ilk kullanıcısı tek kayıtta oluşturulur; <paramref name="firstUser"/> null ise yalnız acente.</summary>
    Task<(bool Success, string? Error, int? AgencyId)> CreateAsync(AgencyCreateDto dto, AgencyUserCreateDto? firstUser);
    Task<List<AgencySummaryDto>> GetSummariesAsync();
    Task<int> CountPendingRequestsAsync();
    Task<List<AgencyRequestDto>> GetPendingRequestsAsync();
    Task<int> CountReservationsAsync(int agencyId);
    Task<AgencyReservationGroupsDto> GetPanelReservationsAsync(int agencyId, DateTime today, int limit = 50);
    /// <summary>Giriş tarihi <paramref name="from"/>–<paramref name="to"/> (dahil) arasındaki rezervasyonlar; acente yoksa null.</summary>
    Task<AgencyStatementDto?> GetStatementAsync(int agencyId, DateTime from, DateTime to);
}
