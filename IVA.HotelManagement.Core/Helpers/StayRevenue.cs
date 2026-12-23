namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Equal allocation of the stored total to nights, with checkout exclusive. Differences of
/// cumulative rounded amounts preserve every cent across months/years. Zero-night stays
/// belong to the arrival day; historical nightly prices are not invented.
/// </summary>
public static class StayRevenue
{
    public static decimal Share(DateTime checkIn, DateTime checkOut, decimal total, DateTime from, DateTime to) =>
        to <= from ? 0m : UpTo(checkIn, checkOut, total, to) - UpTo(checkIn, checkOut, total, from);

    public static int Nights(DateTime checkIn, DateTime checkOut, DateTime from, DateTime to)
    {
        var start = checkIn.Date > from.Date ? checkIn.Date : from.Date;
        var end = checkOut.Date < to.Date ? checkOut.Date : to.Date;
        return end > start && to > from ? (end - start).Days : 0;
    }

    private static decimal UpTo(DateTime checkIn, DateTime checkOut, decimal total, DateTime boundary)
    {
        if (boundary == DateTime.MaxValue) return total;
        if (boundary == DateTime.MinValue) return 0m;
        var nights = (checkOut.Date - checkIn.Date).Days;
        if (nights <= 0) return boundary.Date > checkIn.Date ? total : 0m;
        var elapsed = Math.Clamp((boundary.Date - checkIn.Date).Days, 0, nights);
        return elapsed == nights ? total : Math.Round(total * elapsed / nights, 2, MidpointRounding.AwayFromZero);
    }
}
