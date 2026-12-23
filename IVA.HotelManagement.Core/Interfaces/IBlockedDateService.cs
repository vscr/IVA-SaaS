using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IBlockedDateService
{
    Task<List<BlockedDate>> GetByRoomIdAsync(int roomId);
    Task<List<BlockedDate>> GetByRoomIdAndDateRangeAsync(int roomId, DateTime start, DateTime end);
    Task<bool> IsRoomBlockedAsync(int roomId, DateTime checkIn, DateTime checkOut);
    Task<BlockedDate> AddAsync(int roomId, DateTime startDate, DateTime endDate, string source = "Manual", string? externalId = null, string? notes = null);
    Task DeleteAsync(int id);
    Task DeleteByExternalIdAsync(string externalId);
}
