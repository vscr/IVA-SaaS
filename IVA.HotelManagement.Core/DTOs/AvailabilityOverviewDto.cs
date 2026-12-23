namespace IVA.HotelManagement.Core.DTOs;

public class AvailabilityOverviewDto
{
    /// <summary>Tüm odalar dolu olan günler (kırmızı)</summary>
    public List<string> FullyBlockedDates { get; set; } = new();

    /// <summary>En az bir oda boş olan günler (yeşil) — sadece gerekirse kullanılır</summary>
    public List<string> PartiallyAvailableDates { get; set; } = new();

    public int TotalRooms { get; set; }
}