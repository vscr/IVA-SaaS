using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomPricingService
{
    Task<List<RoomPricingListDto>> GetAllPricingsAsync();
    Task<RoomPricingDto?> GetForEditAsync(int id);
    Task<(bool Success, string? Error)> CreateAsync(RoomPricingDto dto);
    Task<(bool Success, string? Error)> UpdateAsync(RoomPricingDto dto);
    Task<(bool Success, string? Error)> DeleteAsync(int id);
    Task<(bool Success, string? Error)> DeleteBulkAsync(List<int> ids);
    Task<decimal> GetPriceForDateAsync(int roomId, DateTime date);
    Task<decimal> CalculateTotalPriceAsync(int roomId, DateTime checkIn, DateTime checkOut, int guestCount = 1);
    /// <summary>Oda bedelinin gece gece kırılımı (yan etkisiz); toplamı <see cref="CalculateTotalPriceAsync"/> ile aynıdır. Oda yoksa null.</summary>
    Task<RoomPriceBreakdown?> CalculateBreakdownAsync(int roomId, DateTime checkIn, DateTime checkOut, int guestCount = 1);
}
