using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlConcurrentSameFeedCreatesOneReservationAndOneNotice() => WithDatabase(async (options, _) =>
    {
        await using var first = await Fixture.Create(options, A);
        await using var second = await Fixture.Create(options, A);
        first.Http.Body = Calendar(DatedEvent("concurrent", Start, Start.AddDays(2)));
        second.Http.Body = first.Http.Body;

        var results = await Task.WhenAll(first.Sync(), second.Sync());
        Assert.All(results, r => Assert.Empty(r.Warnings));
        first.Db.ChangeTracker.Clear();
        Assert.Single(await first.Db.Reservations.Where(r => r.ExternalId == "concurrent").ToListAsync());
        Assert.Equal(1, first.Notifications.Calls.Count + second.Notifications.Calls.Count);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFailedSaveRollsBackAndClearsTrackedChangesBeforeLaterSave() => WithDatabase(async (options, platform) =>
    {
        await using (var setup = await Fixture.Create(options, A))
        {
            setup.Http.Body = Calendar(DatedEvent("rollback", Start, Start.AddDays(2)));
            Assert.Empty((await setup.Sync()).Warnings);
        }

        var interceptor = new FailNextSave();
        var intercepted = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(platform.Database.GetConnectionString())
            .AddInterceptors(interceptor).Options;
        await using var f = await Fixture.Create(intercepted, A);
        f.Http.Body = Calendar(DatedEvent("rollback", Start.AddDays(3), Start.AddDays(5)));
        interceptor.Fail = true;
        Assert.Single((await f.Sync()).Warnings);
        Assert.Empty(f.Notifications.Calls);
        await f.Db.SaveChangesAsync();
        f.Db.ChangeTracker.Clear();
        var original = await f.Db.Reservations.SingleAsync(r => r.ExternalId == "rollback");
        Assert.Equal((Start, Start.AddDays(2)), (original.CheckInDate, original.CheckOutDate));
    });

    private sealed class FailNextSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Fail) { Fail = false; throw new InvalidOperationException("Injected save failure"); }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
