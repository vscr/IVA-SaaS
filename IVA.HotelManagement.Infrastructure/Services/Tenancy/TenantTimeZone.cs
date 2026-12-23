namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

// Resolves a tenant's configured time zone id to a TimeZoneInfo. Unknown/invalid ids fall back to
// the platform default (Europe/Istanbul), then UTC, so a bad value never crashes a background job.
public static class TenantTimeZone
{
    public const string Default = "Europe/Istanbul";

    public static TimeZoneInfo Resolve(string? id)
    {
        foreach (var candidate in new[] { id, Default })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { return TimeZoneInfo.FindSystemTimeZoneById(candidate); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Utc;
    }

    public static DateTime NowIn(string? id) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Resolve(id));

    public static (DateTime FromUtc, DateTime ToUtc) DayBoundsUtc(DateTime day, string? id)
    {
        var zone = Resolve(id);
        var start = DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
        return (StartUtc(start, zone), StartUtc(start.AddDays(1), zone));
    }

    private static DateTime StartUtc(DateTime local, TimeZoneInfo zone)
    {
        // Bazı saat dilimlerinde yaz saati geçişi tam gece yarısındadır.
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        if (zone.IsAmbiguousTime(local))
            return DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
