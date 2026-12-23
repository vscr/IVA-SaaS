using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ICalOwnershipTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlMigrationRoundTripPreservesLegacyRowsAndEnforcesOnlyNonNullScopedIdentity() => WithDatabase(async (options, platform) =>
    {
        Assert.False(platform.Database.HasPendingModelChanges());
        // The app intentionally keeps legacy timestamp mapping for existing hotel data.
        Assert.Equal("timestamp without time zone", platform.Model.FindEntityType(typeof(Reservation))!
            .FindProperty(nameof(Reservation.CheckInDate))!.GetColumnType());
        Assert.Equal("timestamp without time zone", platform.Model.FindEntityType(typeof(Reservation))!
            .FindProperty(nameof(Reservation.CheckOutDate))!.GetColumnType());
        Assert.Equal("timestamp without time zone", platform.Model.FindEntityType(typeof(Tenant))!
            .FindProperty(nameof(Tenant.CreatedAt))!.GetColumnType());
        var timestampColumns = await platform.Database.SqlQueryRaw<string>(
            "SELECT table_name || '.' || column_name || ':' || data_type AS \"Value\" " +
            "FROM information_schema.columns WHERE (table_name = 'Reservations' AND column_name IN ('CheckInDate', 'CheckOutDate')) " +
            "OR (table_name = 'Tenants' AND column_name = 'CreatedAt') ORDER BY table_name, column_name").ToArrayAsync();
        Assert.Equal(new[]
        {
            "Reservations.CheckInDate:timestamp without time zone",
            "Reservations.CheckOutDate:timestamp without time zone",
            "Tenants.CreatedAt:timestamp without time zone"
        }, timestampColumns);
        await using var a = await Fixture.Create(options, A);
        a.Add("legacy-duplicate", null);
        a.Add("legacy-duplicate", null);
        await a.Db.SaveChangesAsync();
        var legacy = (await a.Db.Reservations.AsNoTracking().OrderBy(r => r.Id).ToListAsync()).Select(Snapshot).ToArray();
        var migrations = platform.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, m => m.EndsWith("_AddReservationImportOwner", StringComparison.Ordinal));
        Assert.True(index > 0);
        const string ownerIndex = "IX_Reservations_TenantId_RoomId_ImportOwner_ExternalId";
        var beforeIndexes = await IndexNames(platform);
        Assert.Contains("IX_Reservations_TenantId_RoomId", beforeIndexes);
        Assert.Contains(ownerIndex, beforeIndexes);

        await platform.GetService<IMigrator>().MigrateAsync(migrations[index - 1]);
        Assert.DoesNotContain("ImportOwner", await ColumnNames(platform));
        Assert.Equal(beforeIndexes.Where(i => i != ownerIndex), await IndexNames(platform));
        Assert.Equal(2, await platform.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM \"Reservations\"").SingleAsync());
        await platform.GetService<IMigrator>().MigrateAsync(migrations[index]);
        Assert.Contains("ImportOwner", await ColumnNames(platform));
        Assert.Equal(beforeIndexes, await IndexNames(platform));
        // The current Reservation model includes later columns; read entity rows only
        // after restoring the current schema, while index/column assertions above
        // still exercise the historical migration boundary.
        await platform.Database.MigrateAsync();
        a.Db.ChangeTracker.Clear();
        Assert.Equal(legacy, (await a.Db.Reservations.OrderBy(r => r.Id).ToListAsync()).Select(Snapshot).ToArray());
        var definition = await platform.Database.SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname = 'IX_Reservations_TenantId_RoomId_ImportOwner_ExternalId'").SingleAsync();
        Assert.Contains("UNIQUE INDEX", definition);
        Assert.Contains("\"ImportOwner\" IS NOT NULL", definition);
        Assert.Contains("\"ExternalId\" IS NOT NULL", definition);

        a.Add("scoped", Owner);
        a.Add("scoped", "browser:airbnb");
        a.Add("scoped", Owner, room: a.Rooms[1]);
        a.Add(null, Owner);
        a.Add(null, Owner);
        a.Add(null, null);
        a.Add(null, null);
        await a.Db.SaveChangesAsync();
        await using var b = await Fixture.Create(options, B);
        b.Add("scoped", Owner);
        await b.Db.SaveChangesAsync();
        var duplicate = a.Add("scoped", Owner);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => a.Db.SaveChangesAsync());
        var postgres = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
        Assert.Equal(ownerIndex, postgres.ConstraintName);
        a.Db.Entry(duplicate).State = EntityState.Detached;
        Assert.Equal(9, await a.Db.Reservations.CountAsync());
        Assert.Equal(1, await b.Db.Reservations.CountAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlNullOwnerCollisionAndCancellationScopeUseSqlNullSemantics() => WithDatabase(async (options, _) =>
    {
        await using var b = await Fixture.Create(options, B);
        var otherTenant = b.Add("shared", null);
        await b.Db.SaveChangesAsync();
        await using var f = await Fixture.Create(options, A);
        var otherRoom = f.Add("shared", null, room: f.Rooms[1]);
        var channex = f.Add("channex:missing", null);
        var manual = f.Add("manual-missing", null, ReservationSources.Direct);
        var browser = f.Add("browser-missing", "browser:airbnb");
        var owned = f.Add("owned-missing", Owner, ReservationSources.Direct);
        await f.Db.SaveChangesAsync();
        f.Http.Body = Calendar(Event("shared"));
        Assert.Single((await f.Sync()).Warnings);
        Assert.Equal(ReservationStatus.Cancelled, owned.Status);
        Assert.All(new[] { otherRoom, channex, manual, browser }, r => Assert.Equal(ReservationStatus.Confirmed, r.Status));
        var nullCollision = f.Add("collision", null, ReservationSources.Direct);
        nullCollision.Status = ReservationStatus.Cancelled;
        nullCollision.CheckInDate = DateTime.Today.AddDays(-4);
        nullCollision.CheckOutDate = DateTime.Today.AddDays(-2);
        f.AddBlock();
        await f.Db.SaveChangesAsync();
        f.Notifications.Calls.Clear();
        f.Http.Body = Calendar(Event("first-valid"), Event("collision"));
        await AssertRejectedUnchanged(f);
        await b.Db.Entry(otherTenant).ReloadAsync();
        Assert.Equal(ReservationStatus.Confirmed, otherTenant.Status);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlOwnedMoveGuardRunsUnderRealRoomLockAndRetainsOwner() => WithDatabase(async (options, _) =>
    {
        await using var f = await Fixture.Create(options, A);
        await CheckRoomMove(f);
    });

    private static Task<List<string>> IndexNames(ApplicationDbContext db) => db.Database.SqlQueryRaw<string>(
        "SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = 'Reservations'").OrderBy(s => s).ToListAsync();
    private static Task<List<string>> ColumnNames(ApplicationDbContext db) => db.Database.SqlQueryRaw<string>(
        "SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_name = 'Reservations'").OrderBy(s => s).ToListAsync();

    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "A", IsActive = true }, new Tenant { Id = B, Slug = "b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();
            await test(options, platform);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await platform.Database.EnsureDeletedAsync();
        }
    }
}
