using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantDataIsolationTests
{
    private static readonly Guid A = SingleTenantCompatibility.TenantId;
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [Fact]
    public async Task QueriesFindAndSettingsStayInTheirTenantAcrossSharedModel()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var first = Db(options, A);
        var room = new Room { Name = "Hotel A Room", RoomCode = "101" };
        first.Rooms.Add(room);
        first.SiteSettings.Add(new SiteSetting { Key = "business_name", Value = "A" });
        await first.SaveChangesAsync();
        await using var second = Db(options, B);
        second.Rooms.Add(new Room { Name = "Hotel B Room", RoomCode = "101" });
        second.SiteSettings.Add(new SiteSetting { Key = "business_name", Value = "B" });
        await second.SaveChangesAsync();
        Assert.Equal("A", (await first.SiteSettings.SingleAsync()).Value);
        Assert.Equal("B", (await second.SiteSettings.SingleAsync()).Value);
        Assert.Null(await second.Rooms.FindAsync(room.Id));
        Assert.All(await second.Rooms.ToListAsync(), r => Assert.Equal(B, r.TenantId));
        await using var unresolved = new ApplicationDbContext(options);
        Assert.Empty(await unresolved.Rooms.ToListAsync());
    }

    [Fact]
    public async Task ContextlessAndExplicitForeignWritesFail()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var unresolved = new ApplicationDbContext(options);
        unresolved.Rooms.Add(new Room { Name = "No tenant" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => unresolved.SaveChangesAsync(false));
        await using var first = Db(options, A);
        first.Rooms.Add(new Room { TenantId = B, Name = "Foreign" });
        Assert.Throws<InvalidOperationException>(() => first.SaveChanges(false));
    }

    [Fact]
    public void EveryOwnedModelHasFilterConcurrencyAndSameTenantForeignKeys()
    {
        using var db = Db(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql("Host=localhost;Database=ModelOnly;Username=postgres;Password=postgres").Options, A);
        var owned = db.Model.GetEntityTypes().Where(t => typeof(ITenantOwned).IsAssignableFrom(t.ClrType)).ToList();
        Assert.True(owned.Count >= 30);
        foreach (var entity in owned)
        {
            Assert.NotEmpty(entity.GetDeclaredQueryFilters());
            Assert.True(entity.FindProperty("TenantId")!.IsConcurrencyToken);
            Assert.All(entity.GetIndexes().Where(i => i.IsUnique), i => Assert.Contains(i.Properties, p => p.Name == "TenantId"));
            foreach (var fk in entity.GetForeignKeys().Where(f => typeof(ITenantOwned).IsAssignableFrom(f.PrincipalEntityType.ClrType)))
            {
                Assert.Equal("TenantId", fk.Properties[0].Name);
                Assert.Equal("TenantId", fk.PrincipalKey.Properties[0].Name);
            }
        }
    }

    [LocalSqlFact]
    public async Task SqlMigrationBackfillConstraintsAndDetachedAttacks()
    {
        // Always a new disposable database on the local instance. Never accepts an existing database name.
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var setup = Db(options, A);
        try
        {
            await setup.Database.MigrateAsync();
            // Migrations were collapsed to a single InitialPg (no intermediate backfill step), so create
            // the catalog rows the isolation/lock/outbox assertions below depend on (tenant-owned writes
            // FK to Tenant). A is the compatibility hotel, B a second hotel.
            setup.Tenants.Add(new Tenant { Id = A, Slug = "legacy-hotel", Name = "Hotel A", IsActive = true });
            setup.Tenants.Add(new Tenant { Id = B, Slug = "hotel-b", Name = "Hotel B", IsActive = true });
            await setup.SaveChangesAsync();

            await using (var lockDbA = Db(options, A))
            await using (var lockDbB = Db(options, B))
            await using (var competingDbA = Db(options, A))
            {
                await using var lockA = new IVA.HotelManagement.Infrastructure.Services.Channels.ChannexDatabaseLock(lockDbA);
                await using var lockB = new IVA.HotelManagement.Infrastructure.Services.Channels.ChannexDatabaseLock(lockDbB);
                await using var competingA = new IVA.HotelManagement.Infrastructure.Services.Channels.ChannexDatabaseLock(competingDbA);
                await lockA.AcquireAsync(default);
                await lockB.AcquireAsync(default); // Different hotels do not block each other.
                await Assert.ThrowsAsync<IVA.HotelManagement.Infrastructure.Services.Channels.ChannexStagingException>(() => competingA.AcquireAsync(default));
                await lockA.DisposeAsync();
                await competingA.AcquireAsync(default); // Release restores access for the same hotel.
            }

            // General job locks: same job/tenant contends; independent jobs/hotels do not.
            await using (var lockDb = Db(options, A))
            await using (var competitorDb = Db(options, A))
            await using (var otherDb = Db(options, B))
            await using (var differentJobDb = Db(options, A))
            {
                await using var held = new TenantJobLock(lockDb);
                await using var competitor = new TenantJobLock(competitorDb);
                await using var other = new TenantJobLock(otherDb);
                await using var differentJob = new TenantJobLock(differentJobDb);
                Assert.True(await held.TryAcquireAsync("outbox", default));
                Assert.False(await competitor.TryAcquireAsync("outbox", default));
                Assert.True(await other.TryAcquireAsync("outbox", default));
                Assert.True(await differentJob.TryAcquireAsync("expiry", default));
                await held.DisposeAsync();
                Assert.True(await competitor.TryAcquireAsync("outbox", default));
            }

            await using (var first = Db(options, A))
            await using (var duplicate = Db(options, A))
            await using (var other = Db(options, B))
            {
                var kind = IVA.HotelManagement.Core.Enums.NotificationOutboxKind.CheckInReminders;
                var one = new IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxService(first);
                var two = new IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxService(duplicate);
                var three = new IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxService(other);
                var outcomes = await Task.WhenAll(
                    one.EnqueueAndSaveAsync(kind, "checkin:2026-09-16", null, default),
                    two.EnqueueAndSaveAsync(kind, "checkin:2026-09-16", null, default));
                Assert.Single(outcomes.Where(x => x));
                Assert.True(await three.EnqueueAndSaveAsync(kind, "checkin:2026-09-16", null, default));
                Assert.Single(await first.NotificationOutbox.ToListAsync());
                Assert.Single(await other.NotificationOutbox.ToListAsync());
            }

            var firstRoom = new Room { Name = "A", RoomCode = "101" };
            setup.Rooms.Add(firstRoom);
            await setup.SaveChangesAsync();
            await using (var second = Db(options, B))
            {
                var secondRoom = new Room { Name = "B", RoomCode = "101" };
                second.Rooms.Add(secondRoom); // Same code allowed in another hotel.
                second.SiteSettings.Add(new SiteSetting { Key = "legacy_probe", Value = "B" });
                await second.SaveChangesAsync();
                Assert.Null(await second.Rooms.FindAsync(firstRoom.Id));
                second.Reservations.Add(new Reservation { RoomId = firstRoom.Id, GuestName = "Cross-tenant", CheckInDate = DateTime.Today, CheckOutDate = DateTime.Today.AddDays(1) });
                await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
            }
            await using (var attack = Db(options, B))
            {
                var forged = new Room { Id = firstRoom.Id, TenantId = B, Name = "Hijacked", RoomCode = "101" };
                attack.Attach(forged);
                attack.Entry(forged).Property(r => r.Name).IsModified = true;
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => attack.SaveChangesAsync());
            }
            await using (var attack = Db(options, B))
            {
                attack.Remove(new Room { Id = firstRoom.Id, TenantId = B });
                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => attack.SaveChangesAsync());
            }
            await using (var duplicate = Db(options, A))
            {
                duplicate.Rooms.Add(new Room { Name = "Duplicate A", RoomCode = "101" });
                await Assert.ThrowsAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
            }
            await using var verify = Db(options, A);
            Assert.Equal("A", (await verify.Rooms.SingleAsync()).Name);
            Assert.Empty(await verify.Reservations.ToListAsync());
            var valid = new Reservation { RoomId = firstRoom.Id, GuestName = "Valid", CheckInDate = DateTime.Today, CheckOutDate = DateTime.Today.AddDays(1) };
            verify.Reservations.Add(valid);
            var connection = new ChannelConnection { ProviderCode = "test", DisplayName = "Test" };
            verify.ChannelConnections.Add(connection);
            await verify.SaveChangesAsync();
            verify.ChannelBookingRevisions.Add(new ChannelBookingRevision { ChannelConnectionId = connection.Id,
                ReservationId = valid.Id, ExternalRevisionId = "test-revision", ExternalBookingId = "test-booking", UniqueBookingId = "test-booking" });
            await verify.SaveChangesAsync();
            verify.ChangeTracker.Clear();
            await new IVA.HotelManagement.Infrastructure.Repositories.ReservationRepository(verify)
                .DeleteAsync(await verify.Reservations.SingleAsync());
            Assert.Empty(await verify.Reservations.ToListAsync());
            Assert.Null((await verify.ChannelBookingRevisions.SingleAsync()).ReservationId);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenantId) => new(options, new TestContext(tenantId));
    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    public sealed class LocalSqlFactAttribute : FactAttribute
    {
        public LocalSqlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("IVA_RUN_SQL_TESTS") != "1")
                Skip = "Set IVA_RUN_SQL_TESTS=1 to run against a new disposable PostgreSQL database.";
        }
    }

    public sealed class LocalSqlTheoryAttribute : TheoryAttribute
    {
        public LocalSqlTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable("IVA_RUN_SQL_TESTS") != "1")
                Skip = "Set IVA_RUN_SQL_TESTS=1 to run against a new disposable PostgreSQL database.";
        }
    }
}
