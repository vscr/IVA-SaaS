using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexChangePostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task BusinessSaveAndNotificationCommitOrRollbackTogetherAndRemainTenantScoped()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = a, Slug = "event-a", Name = "A" }, new Tenant { Id = b, Slug = "event-b", Name = "B" });
            await platform.SaveChangesAsync();
            foreach (var tenant in new[] { a, b })
            {
                await using var seed = new ApplicationDbContext(options, new Context(tenant));
                seed.ChannelConnections.Add(new ChannelConnection { ProviderCode = "channex-staging", DisplayName = "Test", ApiBaseUrl = "https://staging.channex.io/api/v1/" });
                seed.Rooms.Add(new Room { Name = "Room", RoomCode = "101", Capacity = 2, BasePrice = 100 });
                await seed.SaveChangesAsync();
            }
            await using (var write = new ApplicationDbContext(options, new Context(a)))
            {
                await using var transaction = await write.Database.BeginTransactionAsync();
                (await write.Rooms.SingleAsync()).BasePrice = 200;
                await write.SaveChangesAsync();
                Assert.Single(await write.ChannelSyncOutbox.ToListAsync());
                await transaction.RollbackAsync();
            }
            await using (var restart = new ApplicationDbContext(options, new Context(a)))
            {
                Assert.Equal(100, (await restart.Rooms.SingleAsync()).BasePrice);
                Assert.Empty(await restart.ChannelSyncOutbox.ToListAsync());
                (await restart.Rooms.SingleAsync()).BasePrice = 300;
                restart.SaveChanges();
            }
            await using (var restart = new ApplicationDbContext(options, new Context(a)))
            {
                Assert.Equal(300, (await restart.Rooms.SingleAsync()).BasePrice);
                var marker = Assert.Single(await restart.ChannelSyncOutbox.ToListAsync());
                Assert.Equal(a, marker.TenantId);
                Assert.Equal((await restart.ChannelConnections.SingleAsync()).Id, marker.ChannelConnectionId);
            }
            await using (var other = new ApplicationDbContext(options, new Context(b)))
            {
                Assert.Empty(await other.ChannelSyncOutbox.ToListAsync());
                Assert.Equal(100, (await other.Rooms.SingleAsync()).BasePrice);
            }
            await using (var retry = new ApplicationDbContext(options, new Context(a)))
            {
                (await retry.Rooms.SingleAsync()).BasePrice = 400;
                var duplicate = new Room { Name = "Duplicate", RoomCode = "101", Capacity = 2, BasePrice = 100 };
                retry.Rooms.Add(duplicate);
                await Assert.ThrowsAsync<DbUpdateException>(() => retry.SaveChangesAsync());
                await using (var unchanged = new ApplicationDbContext(options, new Context(a)))
                {
                    Assert.Equal(300, (await unchanged.Rooms.SingleAsync()).BasePrice);
                    Assert.Single(await unchanged.ChannelSyncOutbox.ToListAsync());
                }
                retry.Entry(duplicate).State = EntityState.Detached;
                await retry.SaveChangesAsync();
            }
            await using (var restarted = new ApplicationDbContext(options, new Context(a)))
            {
                Assert.Equal(400, (await restarted.Rooms.SingleAsync()).BasePrice);
                Assert.Equal(2, await restarted.ChannelSyncOutbox.CountAsync()); // Failed save did not duplicate its marker.
            }
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "events", "Events");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "test";
    }
}
