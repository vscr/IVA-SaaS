using IVA.HotelManagement.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    [Fact]
    public async Task ActiveChannexStopsAirbnbAndBookingFeedsAndLeavesTheirRecordsAlone()
    {
        await using var f = await Fixture.Create();
        f.Settings.Values["ical_booking_102"] = "https://feeds.example.test/booking";
        f.Http.Body = Calendar(Event("shared-feed-uid"));

        var first = await f.Sync();
        Assert.Equal(2, first.CompletedFeeds);
        Assert.Single(await f.Db.Reservations.ToListAsync());
        Assert.Single(await f.Db.BlockedDates.ToListAsync());

        var db = f.Db;
        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Id == db.CurrentTenantId);
        if (tenant == null)
            db.Tenants.Add(tenant = new Tenant { Id = db.CurrentTenantId, Slug = "source-test", Name = "Source Test", IsActive = true });
        tenant.ChannexWebhookEnabled = true;
        await db.SaveChangesAsync();

        f.Http.Body = Calendar();
        var second = await f.Sync();
        Assert.Equal(2, second.Warnings.Count);
        Assert.All(second.Warnings, w => Assert.Contains("Channex", w));
        Assert.Single(await f.Db.Reservations.ToListAsync());
        Assert.Single(await f.Db.BlockedDates.ToListAsync());
    }
}
