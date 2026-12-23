using IVA.HotelManagement.Core.Helpers;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 16.11.2026: iCal senkron limiti tek genel ayar (IcalSyncWindow). Senkron işi her kanal için bu değeri kullanır; genel ayar
// yoksa eski kanal değerlerinin en genişi geçerlidir.
public sealed partial class ICalOwnershipTests
{
    private static string EventAt(string uid, DateTime start) =>
        $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART;VALUE=DATE:{start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{start.AddDays(2):yyyyMMdd}\r\nSUMMARY:Reserved\r\nEND:VEVENT\r\n";

    [Theory]
    // general, airbnb(legacy), booking(legacy), event in N months, expected import
    [InlineData(null, "2", "6", 4, true)]    // türetilen: en geniş (6) → Airbnb da 4 ay sonrasını alır (eskiden 2 ayla atlardı)
    [InlineData(null, "2", "3", 4, false)]   // türetilen 3 ay
    [InlineData("5", "1", "1", 4, true)]     // genel ayar eski değerleri geçersiz kılar
    [InlineData("3", "12", "12", 4, false)]
    public async Task SyncJobUsesTheGeneralLimitForEveryFeed(string? general, string? airbnb, string? booking, int monthsAhead, bool imported)
    {
        await using var f = await Fixture.Create();
        if (general != null) f.Settings.Values[IcalSyncWindow.SettingKey] = general;
        if (airbnb != null) f.Settings.Values["ical_airbnb_sync_months"] = airbnb;
        if (booking != null) f.Settings.Values["ical_booking_sync_months"] = booking;
        var start = DateTime.Today.AddMonths(monthsAhead);

        // Airbnb (rezervasyon) ve Booking.com (bloke) aynı limitle.
        f.Http.Body = Calendar(EventAt("far-away", start));
        f.Settings.Values["ical_booking_102"] = "https://feeds.example.test/booking";
        var result = await f.Sync();

        Assert.Empty(result.Warnings);
        Assert.Equal(imported, await f.Db.Reservations.AnyAsync(r => r.ExternalId == "far-away"));
        Assert.Equal(imported, await f.Db.BlockedDates.AnyAsync(b => b.Source == "Booking"));
    }
}
