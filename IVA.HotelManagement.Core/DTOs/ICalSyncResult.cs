namespace IVA.HotelManagement.Core.DTOs;

public sealed class ICalSyncResult
{
    public int CompletedFeeds { get; set; }
    public List<string> Warnings { get; } = new();
}

public sealed record ICalOwnershipReview(int ReservationId, int RoomId, string RoomCode);
