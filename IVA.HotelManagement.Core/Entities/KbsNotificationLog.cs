using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class KbsNotificationLog : BaseEntity
{
    public int ReservationGuestId { get; set; }
    public ReservationGuest ReservationGuest { get; set; } = null!;

    [Required, MaxLength(20)]
    public string Operation { get; set; } = string.Empty;

    public bool Success { get; set; }
    public int? ErrorCode { get; set; }

    // Ham SOAP isteği/yanıtı ve kimlik bilgileri bilinçli olarak saklanmaz.
    [MaxLength(500)]
    public string? Message { get; set; }

    public DateTime CompletedAt { get; set; } = DateTime.UtcNow;
}
