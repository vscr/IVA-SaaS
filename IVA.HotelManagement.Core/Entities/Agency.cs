namespace IVA.HotelManagement.Core.Entities;

public class Agency : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public string? Notes { get; set; }
    public bool CanCreateConfirmedReservations { get; set; }
    /// <summary>Last successful phone-portal login, stored in UTC; null means never logged in.</summary>
    public DateTime? LastLoginAt { get; set; }

    public ICollection<AgencyRoomPrice> RoomPrices { get; set; } = new List<AgencyRoomPrice>();
    public ICollection<Reservation> Reservations { get; set; } = new List<Reservation>();
    public ICollection<AgencyUser> Users { get; set; } = new List<AgencyUser>();
}
