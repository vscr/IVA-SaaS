namespace IVA.HotelManagement.Core.DTOs;

/// <summary>
/// Tek bir günün takvim verisi
/// </summary>
public class CalendarDayDto
{
    public DateTime Date { get; set; }
    public int Day => Date.Day;

    /// <summary>
    /// available, occupied, checkin, checkout, checkin-checkout (aynı gün giriş-çıkış)
    /// </summary>
    public string Status { get; set; } = "available";

    /// <summary>O gün için gecelik fiyat (TL)</summary>
    public decimal Price { get; set; }

    /// <summary>Sezon adı (varsa)</summary>
    public string? SeasonName { get; set; }

    /// <summary>Baz fiyattan farklı mı?</summary>
    public bool IsSeasonal { get; set; }

    // Admin-only alanlar (müşteri tarafında null)
    public string? GuestName { get; set; }
    public int? ReservationId { get; set; }
    public string? ReservationStatus { get; set; }
    public int? NightCount { get; set; }
    public string? BlockedSource { get; set; }
    public string? ExternalUrl { get; set; }

    /// <summary>Heritage: gün detayında kişi sayısı ve kaynak kodu (yalnız panel).</summary>
    public int? GuestCount { get; set; }
    public string? Source { get; set; }

    /// <summary>Heritage: aynı gün çıkış + giriş hücresinde kısaltılmış ad yerine detayda gösterilen tam adlar.</summary>
    public string? FullGuestLabel { get; set; }

    /// <summary>Bloğun gerçek başlangıç/bitiş tarihi (tıklanan gün bloğun ortasında olsa bile tüm aralığı bilmek için)</summary>
    public DateTime? BlockedStartDate { get; set; }
    public DateTime? BlockedEndDate { get; set; }
}

/// <summary>
/// Bir odanın aylık takvim verisi
/// </summary>
public class CalendarRoomMonthDto
{
    public int RoomId { get; set; }
    public string RoomName { get; set; } = string.Empty;
    public string RoomCode { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public decimal BasePrice { get; set; }
    public List<CalendarDayDto> Days { get; set; } = new();

    // Özet
    public int TotalDays { get; set; }
    public int OccupiedDays { get; set; }
    public int AvailableDays => TotalDays - OccupiedDays;
    public decimal OccupancyRate => TotalDays > 0
        ? Math.Round((decimal)OccupiedDays / TotalDays * 100, 1) : 0;
}

/// <summary>
/// Admin: tüm odaların aylık takvimi
/// </summary>
public class CalendarMonthDto
{
    public int Year { get; set; }
    public int Month { get; set; }
    public string MonthName { get; set; } = string.Empty;
    public List<CalendarRoomMonthDto> Rooms { get; set; } = new();

    // Genel özet
    public decimal OverallOccupancyRate => Rooms.Count > 0
        ? Math.Round(Rooms.Average(r => r.OccupancyRate), 1) : 0;
}
