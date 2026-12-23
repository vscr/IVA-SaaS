namespace IVA.HotelManagement.Core.Entities;

public class BlockedDate : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int RoomId { get; set; }
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public string Source { get; set; } = "Manual"; // Manual, Airbnb, Booking
    public string? ExternalId { get; set; }
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    // Navigation
    public Room? Room { get; set; }
}