namespace IVA.HotelManagement.Core.Enums;

/// <summary>Who asks for a reservation status change. The service decides on the current (locked) record.</summary>
public enum ReservationStatusActor
{
    /// <summary>Admin/Manager: every transition the reservation rules allow.</summary>
    Management = 0,

    /// <summary>Front desk (tenant Staff): only <see cref="ReservationStatusTransitions.IsAllowedForFrontDesk"/>.</summary>
    FrontDesk = 1
}

public static class ReservationStatusTransitions
{
    // Check a confirmed guest in; check out a checked-in guest, or a confirmed one whose arrival was never recorded
    // (the calendar's past-day action). The front desk never approves, cancels or reopens a pending/cancelled booking.
    private static readonly HashSet<(ReservationStatus From, ReservationStatus To)> FrontDesk =
    [
        (ReservationStatus.Confirmed, ReservationStatus.CheckedIn),
        (ReservationStatus.Confirmed, ReservationStatus.CheckedOut),
        (ReservationStatus.CheckedIn, ReservationStatus.CheckedOut)
    ];

    public static bool IsAllowedForFrontDesk(ReservationStatus from, ReservationStatus to) => FrontDesk.Contains((from, to));
}
