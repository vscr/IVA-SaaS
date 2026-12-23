namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public sealed class TenantAvailabilityCache(TenantMemoryCache cache)
{
    public void Invalidate(int roomId, DateTime start, DateTime end)
    {
        for (var month = new DateTime(start.Year, start.Month, 1); month <= end; month = month.AddMonths(1))
        {
            cache.Remove($"availability_overview_{month.Year}_{month.Month}");
            cache.Remove($"public_availability_grid_{month.Year}_{month.Month}");
            cache.Remove($"public_room_calendar_{roomId}_{month.Year}_{month.Month}");
        }
    }
}
