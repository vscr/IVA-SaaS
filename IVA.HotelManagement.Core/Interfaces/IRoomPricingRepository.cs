using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomPricingRepository
{
    Task<IAsyncDisposable?> AcquireChannexMutationLockAsync();
    Task<List<RoomPricing>> GetByRoomIdAsync(int roomId);
    Task<RoomPricing?> GetByIdAsync(int id);
    Task<List<RoomPricing>> GetByIdsAsync(List<int> ids);
    Task<RoomPricing?> GetActivePricingAsync(int roomId, DateTime date);
    Task<RoomPricing> CreateAsync(RoomPricing pricing);
    Task CreateRangeAsync(List<RoomPricing> pricings);
    Task UpdateAsync(RoomPricing pricing);
    Task DeleteAsync(RoomPricing pricing);
    Task DeleteRangeAsync(List<RoomPricing> pricings);
    Task<bool> HasOverlapAsync(int roomId, DateTime start, DateTime end, int? excludeId = null);
}
