using IVA.HotelManagement.Core.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    private static string DatedEvent(string uid, DateTime start, DateTime end, string summary = "Reserved") =>
        $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART;VALUE=DATE:{start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{end:yyyyMMdd}\r\nSUMMARY:{summary}\r\nEND:VEVENT\r\n";

    [Fact]
    public async Task AirbnbDateRevisionCancellationAndReactivationPreserveOwnedIdentity()
    {
        await using var f = await Fixture.Create();
        f.Http.Body = Calendar(DatedEvent("changing", Start, Start.AddDays(2)));
        Assert.Empty((await f.Sync()).Warnings);
        var initial = await f.Db.Reservations.SingleAsync();
        var id = initial.Id;

        f.Http.Body = Calendar(DatedEvent("changing", Start.AddDays(3), Start.AddDays(5)));
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        var revised = await f.Db.Reservations.SingleAsync();
        Assert.Equal(id, revised.Id);
        Assert.Equal((Start.AddDays(3), Start.AddDays(5)), (revised.CheckInDate, revised.CheckOutDate));

        f.Http.Body = Calendar(DatedEvent("other", Start.AddDays(10), Start.AddDays(12)));
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(ReservationStatus.Cancelled, (await f.Db.Reservations.SingleAsync(r => r.Id == id)).Status);

        f.Http.Body = Calendar(DatedEvent("changing", Start.AddDays(6), Start.AddDays(8)),
            DatedEvent("other", Start.AddDays(10), Start.AddDays(12)));
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        var reactivated = await f.Db.Reservations.SingleAsync(r => r.Id == id);
        Assert.Equal(ReservationStatus.Confirmed, reactivated.Status);
        Assert.Equal((Start.AddDays(6), Start.AddDays(8)), (reactivated.CheckInDate, reactivated.CheckOutDate));
        Assert.Equal(2, await f.Db.Reservations.CountAsync());
    }

    [Fact]
    public async Task BookingBlockRevisionAndRemovalNeverCreateReservation()
    {
        await using var f = await Fixture.Create();
        f.Settings.Values.Remove("ical_airbnb_101");
        f.Settings.Values["ical_booking_101"] = "https://feeds.example.test/booking";
        f.Http.Body = Calendar(DatedEvent("block", Start, Start.AddDays(2)));
        Assert.Empty((await f.Sync()).Warnings);
        var initial = await f.Db.BlockedDates.SingleAsync();
        var id = initial.Id;

        f.Http.Body = Calendar(DatedEvent("block", Start.AddDays(3), Start.AddDays(6)));
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        var revised = await f.Db.BlockedDates.SingleAsync();
        Assert.Equal(id, revised.Id);
        Assert.Equal((Start.AddDays(3), Start.AddDays(6)), (revised.StartDate, revised.EndDate));

        f.Http.Body = Calendar();
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        Assert.Empty(await f.Db.BlockedDates.ToListAsync());
        Assert.Empty(await f.Db.Reservations.ToListAsync());
    }

    [Fact]
    public async Task ConflictingAirbnbReservationGetsResolvableIssueAndRetriesAfterRoomIsFree()
    {
        await using var f = await Fixture.Create();
        var manual = f.Add(null, null, ReservationSources.Direct);
        await f.Db.SaveChangesAsync();
        f.Http.Body = Calendar(DatedEvent("ota", Start, Start.AddDays(2)));
        Assert.Single((await f.Sync()).Warnings);
        Assert.Equal(1, await f.Db.Reservations.CountAsync());
        var issue = await f.Db.ICalSyncIssues.SingleAsync();
        Assert.False(issue.IsResolved);
        Assert.Equal("ota", issue.ExternalId);

        manual.Status = ReservationStatus.Cancelled;
        await f.Db.SaveChangesAsync();
        Assert.Empty((await f.Sync()).Warnings);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(2, await f.Db.Reservations.CountAsync());
        Assert.True((await f.Db.ICalSyncIssues.SingleAsync()).IsResolved);
        Assert.Equal(Owner, (await f.Db.Reservations.SingleAsync(r => r.ExternalId == "ota")).ImportOwner);
    }
}
