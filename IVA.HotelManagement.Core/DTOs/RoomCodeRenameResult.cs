namespace IVA.HotelManagement.Core.DTOs;

public sealed record RoomCodeRenameResult(bool Success, string? Error = null,
    string? OldCode = null, string? NewCode = null, int MovedSettings = 0);
