using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class SubscriptionServiceTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 10, 26);
    private const string Actor = "synthetic-platform-owner";
    private static SubscriptionUpdate Input(long revision = 0, SubscriptionState state = SubscriptionState.Active) =>
        new(Today.AddDays(-30), Today.AddDays(30), 1234.56m, state, revision, "Synthetic renewal");
    private static ApplicationDbContext Scoped(DbContextOptions<ApplicationDbContext> options, Guid id) => new(options, new Scope(id));

    [Fact]
    public async Task OnlyPlatformCanWriteAndTenantCanReadOnlyItsOwnLicense()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options); await Seed(db);
        var service = new TenantSubscriptionService(db);
        await service.UpdateAsync(A, Input(), Actor);
        await using var own = Scoped(options, A);
        await using var foreign = Scoped(options, B);
        Assert.Equal(1234.56m, (await new TenantSubscriptionService(own).GetAsync(A))!.Fee);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TenantSubscriptionService(foreign).GetAsync(A));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TenantSubscriptionService(own).HistoryAsync(A));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TenantSubscriptionService(own).UpdateAsync(A, Input(1), Actor));
        var license = (await own.TenantSubscriptions.SingleAsync())!; license.Fee = 0;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => own.SaveChangesAsync());
        own.ChangeTracker.Clear();
        own.TenantSubscriptionChanges.Add(new() { HotelId = A, Revision = 2 });
        Assert.Throws<UnauthorizedAccessException>(() => own.SaveChanges());
        var entity = db.Model.FindEntityType(typeof(TenantSubscription))!;
        Assert.Null(entity.FindProperty("TenantId")); // Commercial data never enters hotel export/restore.
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(entity.ClrType));
    }

    [Fact]
    public async Task ActorHistoryIsAppendOnlyAndConfiguredLicenseCannotBeDeleted()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options); await Seed(db);
        var service = new TenantSubscriptionService(db); await service.UpdateAsync(A, Input(), Actor);
        await service.UpdateAsync(A, Input(1, SubscriptionState.Suspended), Actor);
        var history = await service.HistoryAsync(A);
        Assert.Equal(new long[] { 2, 1 }, history.Select(c => c.Revision));
        Assert.All(history, c => { Assert.Equal(Actor, c.ActorUserId); Assert.Equal("platform@example.test", c.ActorName); Assert.NotEmpty(c.AfterJson); });
        Assert.Null(history[1].BeforeJson); Assert.NotNull(history[0].BeforeJson);
        var audit = await db.TenantSubscriptionChanges.FirstAsync(); audit.Reason = "forged";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();
        db.TenantSubscriptions.Remove(await db.TenantSubscriptions.SingleAsync());
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges());
    }

    [Theory]
    [InlineData(-0.01, 0)] [InlineData(1.001, 0)] [InlineData(1, -1)]
    public async Task InvalidFeeOrRevisionWritesNothing(double fee, long revision)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options); await Seed(db);
        await Assert.ThrowsAsync<ArgumentException>(() => new TenantSubscriptionService(db).UpdateAsync(A, Input(revision) with { Fee = (decimal)fee }, Actor));
        Assert.Empty(await db.TenantSubscriptions.ToListAsync()); Assert.Empty(await db.TenantSubscriptionChanges.ToListAsync());
    }

    [Fact]
    public async Task InvalidDateStateReasonOrActorNeverCreatesLicense()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options); await Seed(db); var service = new TenantSubscriptionService(db);
        foreach (var input in new[] { Input() with { PeriodEnd = Today.AddDays(-40) }, Input() with { State = (SubscriptionState)99 }, Input() with { Reason = " " }, Input() with { Reason = new string('a', 501) } })
            await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(A, input, Actor));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.UpdateAsync(A, Input(), "unknown"));
        Assert.Empty(await db.TenantSubscriptions.ToListAsync()); Assert.Empty(await db.TenantSubscriptionChanges.ToListAsync());
    }

    [Fact]
    public async Task ExpiryUsesHotelsLocalDateInsteadOfServerDate()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options); await Seed(db);
        var a = await db.Tenants.SingleAsync(t => t.Id == A); a.TimeZoneId = "Europe/Istanbul";
        var b = await db.Tenants.SingleAsync(t => t.Id == B); b.TimeZoneId = "America/Los_Angeles";
        await db.SaveChangesAsync();
        var clock = new Frozen(new DateTimeOffset(2026, 10, 26, 21, 30, 0, TimeSpan.Zero));
        var service = new TenantSubscriptionService(db, clock);
        await service.UpdateAsync(A, Input() with { PeriodEnd = Today.AddDays(-14) }, Actor);
        await service.UpdateAsync(B, Input() with { PeriodEnd = Today.AddDays(-14) }, Actor);
        Assert.Equal(SubscriptionAccess.Expired, (await service.GetStatusAsync(A)).Access);
        Assert.Equal(SubscriptionAccess.Grace, (await service.GetStatusAsync(B)).Access);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFreshUpgradeAndOldRowsStayIntact() => WithDatabase(async (options, db) =>
    {
        // Recreate the latest existing source schema first, then add only the two commercial tables.
        await using (var hotel = Scoped(options, A))
        { hotel.Rooms.Add(new() { RoomCode = "101", Name = "Preserved", BasePrice = 99 }); await hotel.SaveChangesAsync(); }
        await db.GetService<IMigrator>().MigrateAsync("20261026103647_AddPlatformSubscriptions");
        Assert.Equal(39, (await db.Database.GetAppliedMigrationsAsync()).Count());
        Assert.False(db.Database.HasPendingModelChanges());
        await using var check = Scoped(options, A);
        Assert.Equal("Preserved", (await check.Rooms.SingleAsync()).Name);
        Assert.Empty(await db.TenantSubscriptions.ToListAsync());
        var service = new TenantSubscriptionService(db); await service.UpdateAsync(A, Input(), Actor);
        Assert.Single(await db.TenantSubscriptionChanges.ToListAsync());
        Assert.Empty(await check.PaymentEntries.ToListAsync());
        Assert.True(await db.Tenants.Where(t => t.Id == A).Select(t => t.IsActive).SingleAsync()); // old schema: no Tenants.Kind yet
    }, previousSchema: true);

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlConcurrentEditsAndStaleTrackedRowsCannotOverwriteHistory() => WithDatabase(async (options, db) =>
    {
        await new TenantSubscriptionService(db).UpdateAsync(A, Input(), Actor);
        _ = await db.TenantSubscriptions.SingleAsync(); // Already tracked by the first Save.
        await using var second = new ApplicationDbContext(options);
        async Task<bool> Write(ApplicationDbContext context, SubscriptionState state)
        { try { await new TenantSubscriptionService(context).UpdateAsync(A, Input(1, state), Actor); return true; } catch (InvalidOperationException) { return false; } }
        var result = await Task.WhenAll(Write(db, SubscriptionState.Suspended), Write(second, SubscriptionState.Cancelled));
        Assert.Equal(1, result.Count(x => x));
        db.ChangeTracker.Clear();
        Assert.Equal(2, (await db.TenantSubscriptions.SingleAsync()).Revision);
        Assert.Equal(2, await db.TenantSubscriptionChanges.CountAsync());
        Assert.False(await Write(db, SubscriptionState.Active));
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFailedSaveRollsBackBothLicenseAndAudit() => WithDatabase(async (options, db) =>
    {
        var failure = new FailSave();
        var intercepted = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(failure).Options;
        await using var writer = new ApplicationDbContext(intercepted);
        failure.Fail = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => new TenantSubscriptionService(writer).UpdateAsync(A, Input(), Actor));
        await writer.SaveChangesAsync();
        Assert.Empty(await db.TenantSubscriptions.ToListAsync()); Assert.Empty(await db.TenantSubscriptionChanges.ToListAsync());
        await new TenantSubscriptionService(writer).UpdateAsync(A, Input(), Actor);
        Assert.Single(await db.TenantSubscriptionChanges.ToListAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlPlatformSuspensionWaitsForInFlightPanelWriteAndDoesNotBlockAnotherHotel() => WithDatabase(async (options, db) =>
    {
        await new TenantSubscriptionService(db).UpdateAsync(A, Input(), Actor);
        await using var panel = Scoped(options, A);
        var lease = await new TenantSubscriptionService(panel).AcquirePanelWriteLeaseAsync(A);
        try
        {
            await using var update = new ApplicationDbContext(options);
            var pending = new TenantSubscriptionService(update).UpdateAsync(A, Input(1, SubscriptionState.Suspended), Actor);
            // Observe the actual PostgreSQL lock wait, rather than assuming scheduling from a sleep.
            var waiting = false;
            for (var attempt = 0; attempt < 100 && !waiting; attempt++)
            {
                waiting = await db.Database.SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND wait_event='advisory') AS \"Value\"").SingleAsync();
                if (!waiting) await Task.Delay(25);
            }
            Assert.True(waiting); Assert.False(pending.IsCompleted);
            await using var other = new ApplicationDbContext(options);
            await new TenantSubscriptionService(other).UpdateAsync(B, Input(), Actor).WaitAsync(TimeSpan.FromSeconds(10));
            await lease!.DisposeAsync(); lease = null;
            await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True((await new TenantSubscriptionService(panel).GetStatusAsync(A)).IsReadOnly);
        }
        finally { if (lease != null) await lease.DisposeAsync(); }
    });

    private static async Task Seed(ApplicationDbContext db)
    {
        await LegacyTenantRows.InsertAsync(db, A, "license-a", "A", isActive: true); await LegacyTenantRows.InsertAsync(db, B, "license-b", "B", isActive: true);
        db.Users.Add(new ApplicationUser { Id = Actor, UserName = "platform@example.test", Email = "platform@example.test" }); await db.SaveChangesAsync();
    }
    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> work, bool previousSchema = false)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = new ApplicationDbContext(options);
        try { await db.GetService<IMigrator>().MigrateAsync(previousSchema ? "20261011205149_AddPaymentExchangeRateToTry" : null); await Seed(db); await work(options, db); }
        finally { if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException(); await db.Database.EnsureDeletedAsync(); }
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "test", "Test"); public TenantRole? Role => null; public string? UserId => null;
    }
    internal sealed class Frozen(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    private sealed class FailSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Fail)
            {
                Fail = false;
                // The FK orders the license INSERT before its audit INSERT; force the latter to fail in PostgreSQL.
                eventData.Context!.ChangeTracker.Entries<TenantSubscriptionChange>().Single().Entity.ActorName = new string('a', 451);
            }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
}
