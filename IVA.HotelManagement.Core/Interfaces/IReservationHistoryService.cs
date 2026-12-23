using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

/// <summary>05.10.2026 (Faz 6.3): rezervasyon değişiklik geçmişi + tahsilatlar, yeniden eskiye, okunur metinle.</summary>
public interface IReservationHistoryService
{
    Task<List<ReservationHistoryItemDto>> GetAsync(int reservationId);
}
