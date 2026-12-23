using IVA.HotelManagement.Core.Entities;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomRepository
{
    // Hold this tenant's channel lock from the first mutation read through the committed write.
    Task<IAsyncDisposable?> AcquireChannexMutationLockAsync();
    Task<IEnumerable<Room>> GetAllActiveAsync();
    Task<IEnumerable<Room>> GetAllAsync();
    Task<Room?> GetByIdAsync(int id);
    Task<Room?> GetByIdWithReservationsAsync(int id);
    Task<bool> ExistsAsync(int id);
    Task UpdateAsync(Room room);
    Task<Room> CreateAsync(Room room);
    Task<bool> RoomCodeExistsAsync(string roomCode, int? excludeId = null);
    Task<Room?> GetByIdWithImagesAsync(int id);
}
