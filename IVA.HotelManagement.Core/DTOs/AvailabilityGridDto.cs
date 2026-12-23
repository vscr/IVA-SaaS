namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Misafire açık oda × gün müsaitlik ve fiyat görünümü (28.09.2026, rezervasyon wizardı).
/// Yalnız gecenin durumu ve fiyatı taşınır: misafir adı, rezervasyon kimliği, kaynak ya da takip
/// kodu bu modelde YOKTUR. Bir gecenin boş olması konaklamanın tamamının müsait olduğu anlamına
/// gelmez; kesin karar seçilen aralık için ayrıca verilir (<c>IsRoomAvailableAsync</c>).
/// </summary>
public class AvailabilityGridDto
{
    public DateTime From { get; set; }
    public int Days { get; set; }
    public List<AvailabilityGridRoomDto> Rooms { get; set; } = new();
}

public class AvailabilityGridRoomDto
{
    public int RoomId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public int BaseGuestCount { get; set; }
    public decimal ExtraGuestPrice { get; set; }
    public List<AvailabilityGridNightDto> Nights { get; set; } = new();
}

public class AvailabilityGridNightDto
{
    public DateTime Date { get; set; }

    /// <summary><see cref="AvailabilityNightStatus"/> değerlerinden biri.</summary>
    public string Status { get; set; } = AvailabilityNightStatus.Available;

    /// <summary>Gecelik taban fiyat (sezon fiyatı ya da odanın taban fiyatı); ek kişi ücreti hariç.</summary>
    public decimal BasePrice { get; set; }
}

public static class AvailabilityNightStatus
{
    public const string Available = "available";
    /// <summary>İptal edilmemiş bir rezervasyon geceyi kapsıyor.</summary>
    public const string Booked = "booked";
    /// <summary>Panelden/iCal'dan kapatılmış gece (BlockedDates).</summary>
    public const string Closed = "closed";
}
