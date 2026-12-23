using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomService
{
    Task<RoomListDto?> GetByIdAsync(int id);
    Task<IEnumerable<RoomListDto>> GetAllActiveRoomsAsync(string? langCode = null);
    Task<IEnumerable<RoomListDto>> GetAllRoomsAsync();
    Task<RoomDetailDto?> GetRoomDetailAsync(int id, string? langCode = null);
    Task<(bool Success, string? Error)> UpdateRoomAsync(RoomListDto dto);
    Task<(bool Success, string? Error, int? RoomId)> CreateRoomAsync(RoomListDto dto);
    Task<RoomCodeRenameResult> RenameRoomCodeAsync(int roomId, string? newCode, string? expectedCode = null);
    Task<IReadOnlyList<string>> GetRoomCodeAliasesAsync(int roomId);
    Task<(bool Success, string? Error)> RemoveRoomCodeAliasAsync(int roomId, string? alias);
    Task<(bool Success, string? Error)> UpdateIcalSettingsAsync(IReadOnlyDictionary<string, string> values);
}
