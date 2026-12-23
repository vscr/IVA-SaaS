using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    [Theory]
    [InlineData("airbnb")]
    [InlineData("booking")]
    public async Task FeedUrlChangedWhileDownloadingDoesNotWriteOrCancelReservations(string channel)
    {
        await using var f = await Fixture.Create();
        f.Settings.Values.Remove("ical_airbnb_101");
        f.Settings.Values[$"ical_{channel}_101"] = "https://feeds.example.test/before";
        var owned = f.Add("existing", Owner); await f.Db.SaveChangesAsync();
        f.Http.BeforeResponse = () =>
        {
            f.Http.BeforeResponse = null;
            f.Settings.Values[$"ical_{channel}_101"] = "https://feeds.example.test/after";
            return Task.CompletedTask;
        };
        var result = await f.Sync();
        Assert.Equal(0, result.CompletedFeeds);
        Assert.Contains(result.Warnings, w => w.Contains("iCal adresi veya durumu değişmiş"));
        Assert.Equal(Core.Enums.ReservationStatus.Confirmed, owned.Status);
        Assert.Single(await f.Db.Reservations.ToListAsync());
        Assert.Empty(await f.Db.BlockedDates.ToListAsync());
        Assert.Empty(f.Notifications.Calls);
    }

    [TenantDataIsolationTests.LocalSqlTheory]
    [InlineData("airbnb")]
    [InlineData("booking")]
    public Task PostgreSqlFeedFetchedBeforeRenameCannotWriteUsingOldRoomSnapshot(string channel) => WithDatabase(async (options, _) =>
    {
        await using var f = await Fixture.Create(options, A);
        f.Settings.Values.Remove("ical_airbnb_101");
        var url = "https://feeds.example.test/rename";
        f.Settings.Values[$"ical_{channel}_101"] = url;
        f.Http.Body = Calendar(Event("opaque-uid-101"));
        f.Http.BeforeResponse = async () =>
        {
            f.Http.BeforeResponse = null;
            await using var writer = new ApplicationDbContext(options, new TestContext(A));
            var renamed = await new RoomService(new RoomRepository(writer), writer, null!).RenameRoomCodeAsync(f.Rooms[0].Id, "202");
            Assert.True(renamed.Success, renamed.Error);
            f.Settings.Values.Remove($"ical_{channel}_101");
            f.Settings.Values[$"ical_{channel}_202"] = url;
        };
        var stale = await f.Sync();
        Assert.Equal(0, stale.CompletedFeeds);
        Assert.Contains(stale.Warnings, w => w.Contains("Oda kodu veya durumu değişmiş"));
        Assert.Empty(await f.Db.Reservations.ToListAsync());
        Assert.Empty(await f.Db.BlockedDates.ToListAsync());
        Assert.Empty(f.Notifications.Calls);
        f.Db.ChangeTracker.Clear();
        var current = await f.Sync();
        Assert.Equal(1, current.CompletedFeeds); Assert.Empty(current.Warnings);
        if (channel == "airbnb") Assert.Equal("opaque-uid-101", (await f.Db.Reservations.SingleAsync()).ExternalId);
        else Assert.Equal("opaque-uid-101", (await f.Db.BlockedDates.SingleAsync()).ExternalId);
    });
}
