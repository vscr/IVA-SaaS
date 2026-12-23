using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Otelin yerel günündeki listelerin ve sayaçların ortak tanımı. Çıkış günü geceyi tutmaz.</summary>
public sealed class DashboardDay
{
    public List<Reservation> Tonight { get; }
    public List<Reservation> Arrivals { get; }
    public List<Reservation> Departures { get; }
    public List<Reservation> Overdue { get; }

    public DashboardDay(IEnumerable<Reservation> source, DateTime date)
    {
        var day = date.Date;
        var rows = source.Where(r => r.Status is not (ReservationStatus.Cancelled or ReservationStatus.NoShow)).ToList();
        Tonight = rows.Where(r => r.Status is ReservationStatus.Confirmed or ReservationStatus.CheckedIn
            && r.CheckInDate.Date <= day && r.CheckOutDate.Date > day).OrderBy(r => r.Room.RoomCode).ToList();
        Arrivals = rows.Where(r => r.CheckInDate.Date == day).OrderBy(r => r.Status == ReservationStatus.CheckedIn)
            .ThenBy(r => r.Room.RoomCode).ToList();
        Departures = rows.Where(r => r.CheckOutDate.Date == day && r.Status != ReservationStatus.Pending)
            .OrderBy(r => r.Status == ReservationStatus.CheckedOut).ThenBy(r => r.Room.RoomCode).ToList();
        Overdue = rows.Where(r => r.Status == ReservationStatus.CheckedIn && r.CheckOutDate.Date < day)
            .OrderBy(r => r.CheckOutDate).ThenBy(r => r.Room.RoomCode).ToList();
    }
}
