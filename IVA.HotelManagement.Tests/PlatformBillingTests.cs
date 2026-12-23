using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformBillingTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 10, 26);
    private const string Actor = "synthetic-billing-owner";
    private static readonly TimeProvider Clock = new SubscriptionServiceTests.Frozen(new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
    private static PlatformCollectionInput Input() => new(Guid.NewGuid(), 1, Today, 1999.95m, "TRY", PlatformCollectionMethod.BankTransfer, "Synthetic bank reference");
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static PlatformBillingService Service(ApplicationDbContext db) => new(db, Clock);

    [Fact]
    public async Task CollectionsAndLinkedReversalsReconcileWithoutChangingLicenseOrReservationLedger()
    {
        await using var db = new ApplicationDbContext(Memory()); await Seed(db);
        var input = Input(); var service = Service(db); var first = await service.CollectAsync(A, input, Actor);
        Assert.Equal(first.Id, (await service.CollectAsync(A, input, Actor)).Id);
        await service.CollectAsync(A, Input() with { Amount = 500.01m }, Actor);
        var reverse = new PlatformReversalInput(Guid.NewGuid(), first.Id, "Wrong bank reference");
        var reversal = await service.ReverseAsync(A, reverse, Actor);
        Assert.Equal(reversal.Id, (await service.ReverseAsync(A, reverse, Actor)).Id);
        Assert.Equal(-1999.95m, reversal.Amount); Assert.Equal(first.Id, reversal.ReversalOfId);
        var statement = await service.StatementAsync(A);
        Assert.Equal(2499.96m, statement.Gross); Assert.Equal(1999.95m, statement.Reversed); Assert.Equal(500.01m, statement.Net);
        Assert.Equal(3, statement.TotalRows); Assert.Contains(first.Id, statement.ReversedIds);
        Assert.All(statement.Entries, e => { Assert.Equal(Actor, e.ActorUserId); Assert.Equal("billing@example.test", e.ActorName); Assert.Equal("TRY", e.Currency); Assert.Equal(1, e.SubscriptionRevision); });
        Assert.Empty((await service.StatementAsync(B)).Entries);
        Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
        Assert.Equal(1, (await db.TenantSubscriptions.SingleAsync(s => s.HotelId == A)).Revision);
        Assert.All(await db.Tenants.ToListAsync(), t => Assert.True(t.IsActive));
        Assert.Null(db.Model.FindEntityType(typeof(PlatformCollection))!.FindProperty("TenantId"));
        Assert.False(typeof(ITenantOwned).IsAssignableFrom(typeof(PlatformCollection)));
    }

    [Theory]
    [InlineData("zero")] [InlineData("negative")] [InlineData("precision")] [InlineData("overflow")]
    [InlineData("currency")] [InlineData("method")] [InlineData("future")] [InlineData("note")] [InlineData("operation")]
    public async Task InvalidCollectionNeverWrites(string failure)
    {
        await using var db = new ApplicationDbContext(Memory()); await Seed(db);
        var input = failure switch
        {
            "zero" => Input() with { Amount = 0 }, "negative" => Input() with { Amount = -1 },
            "precision" => Input() with { Amount = 1.001m }, "overflow" => Input() with { Amount = 10000000000000000m },
            "currency" => Input() with { Currency = "USD" }, "method" => Input() with { Method = (PlatformCollectionMethod)99 },
            "future" => Input() with { OccurredOn = Today.AddDays(1) }, "note" => Input() with { Note = " " },
            _ => Input() with { OperationId = Guid.Empty }
        };
        await Assert.ThrowsAsync<ArgumentException>(() => Service(db).CollectAsync(A, input, Actor));
        Assert.Empty(await db.PlatformCollections.ToListAsync());
    }

    [Fact]
    public async Task MismatchedRetriesStaleLicenseMissingLicenseAndForeignReversalsAreRejected()
    {
        await using var db = new ApplicationDbContext(Memory()); await Seed(db); var service = Service(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CollectAsync(B, Input(), Actor));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CollectAsync(A, Input() with { ExpectedSubscriptionRevision = 0 }, Actor));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CollectAsync(A, Input(), "missing"));
        var input = Input(); var original = await service.CollectAsync(A, input, Actor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CollectAsync(A, input with { Amount = 1 }, Actor));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReverseAsync(B, new(Guid.NewGuid(), original.Id, "Foreign"), Actor));
        var reversal = await service.ReverseAsync(A, new(Guid.NewGuid(), original.Id, "Correction"), Actor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReverseAsync(A, new(Guid.NewGuid(), original.Id, "Again"), Actor));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReverseAsync(A, new(Guid.NewGuid(), reversal.Id, "Reverse a reversal"), Actor));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReverseAsync(A, new(input.OperationId, original.Id, "Collision"), Actor));
        Assert.Equal(2, await db.PlatformCollections.CountAsync());
        // A successful request remains idempotent even after the license moves to a later revision.
        await new TenantSubscriptionService(db, Clock).UpdateAsync(A, new(Today.AddDays(-1), Today.AddDays(90), 3000, SubscriptionState.Active, 1, "Renew"), Actor);
        Assert.Equal(original.Id, (await service.CollectAsync(A, input, Actor)).Id);
    }

    [Fact]
    public async Task LedgerIsAppendOnlyAndHotelScopeCannotReadOrWriteIt()
    {
        var options = Memory(); await using var db = new ApplicationDbContext(options); await Seed(db);
        var entry = await Service(db).CollectAsync(A, Input(), Actor); entry.Amount = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        db.PlatformCollections.Remove(await db.PlatformCollections.SingleAsync());
        Assert.Throws<InvalidOperationException>(() => db.SaveChanges()); db.ChangeTracker.Clear();
        await using var hotel = new ApplicationDbContext(options, new Scope(A));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(hotel).StatementAsync(A));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(hotel).CollectAsync(A, Input(), Actor));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service(hotel).ReverseAsync(A, new(Guid.NewGuid(), entry.Id, "Denied"), Actor));
        hotel.PlatformCollections.Add(new() { HotelId = A });
        Assert.Throws<UnauthorizedAccessException>(() => hotel.SaveChanges());
    }

    [Fact]
    public async Task TotalsIncludeAllPagesAndLocalDateUsesHotelTimeZone()
    {
        await using var db = new ApplicationDbContext(Memory()); await Seed(db);
        var service = Service(db); PlatformCollection? first = null;
        for (var i = 0; i < 51; i++)
        { var entry = await service.CollectAsync(A, Input() with { Amount = 1.01m }, Actor); first ??= entry; }
        await service.ReverseAsync(A, new(Guid.NewGuid(), first!.Id, "Page correction"), Actor);
        var page = await service.StatementAsync(A, int.MaxValue);
        Assert.Equal(2, page.Page); Assert.Equal(2, page.Pages); Assert.Equal(52, page.TotalRows); Assert.Equal(2, page.Entries.Count);
        Assert.Equal(50.50m, page.Net); Assert.Equal(1, (await service.StatementAsync(A, -1)).Page);
        var late = new PlatformBillingService(db, new SubscriptionServiceTests.Frozen(new(2026, 10, 26, 21, 30, 0, TimeSpan.Zero)));
        await late.CollectAsync(A, Input() with { OccurredOn = Today.AddDays(1) }, Actor); // Istanbul is already tomorrow.
        var hotel = await db.Tenants.SingleAsync(t => t.Id == A); hotel.TimeZoneId = "America/Los_Angeles"; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => late.CollectAsync(A, Input() with { OccurredOn = Today.AddDays(1) }, Actor));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlUpgrade39To40PreservesLicenseAndEnforcesLedgerConstraints() => WithDatabase(async (options, db) =>
    {
        Assert.Equal(39, (await db.Database.GetAppliedMigrationsAsync()).Count());
        await db.GetService<IMigrator>().MigrateAsync("20261026113244_AddPlatformCollections"); Assert.Equal(40, (await db.Database.GetAppliedMigrationsAsync()).Count());
        Assert.False(db.Database.HasPendingModelChanges()); Assert.Empty(await db.PlatformCollections.ToListAsync());
        Assert.Equal(1999.95m, (await db.TenantSubscriptions.SingleAsync()).Fee);
        var original = await Service(db).CollectAsync(A, Input(), Actor);
        async Task Reject(PlatformCollection invalid)
        {
            await using var check = new ApplicationDbContext(options); check.PlatformCollections.Add(invalid);
            await Assert.ThrowsAsync<DbUpdateException>(() => check.SaveChangesAsync());
        }
        PlatformCollection Copy() => new() { HotelId = A, SubscriptionRevision = 1, OperationId = Guid.NewGuid(), OccurredOn = Today,
            Amount = 1, Method = PlatformCollectionMethod.Cash, ActorUserId = Actor, ActorName = "Synthetic", Note = "Constraint" };
        var bad = Copy(); bad.Currency = "EUR"; await Reject(bad);
        bad = Copy(); bad.Amount = -1; await Reject(bad);
        bad = Copy(); bad.OperationId = original.OperationId; await Reject(bad);
        await new TenantSubscriptionService(db, Clock).UpdateAsync(B, new(Today, Today.AddDays(30), 100, SubscriptionState.Active, 0, "B license"), Actor);
        bad = Copy(); bad.HotelId = B; bad.ReversalOfId = original.Id; bad.Amount = -1; await Reject(bad);
        var reversed = await Service(db).ReverseAsync(A, new(Guid.NewGuid(), original.Id, "Once"), Actor);
        bad = Copy(); bad.ReversalOfId = original.Id; bad.Amount = -1; await Reject(bad);
        Assert.Equal(2, await db.PlatformCollections.CountAsync());
    }, previousSchema: true);

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlConcurrentRequestsProduceOneCollectionAndOneReversal() => WithDatabase(async (options, db) =>
    {
        var input = Input();
        await using var second = new ApplicationDbContext(options);
        var collected = await Task.WhenAll(Service(db).CollectAsync(A, input, Actor), Service(second).CollectAsync(A, input, Actor));
        Assert.Equal(collected[0].Id, collected[1].Id);
        async Task<bool> Reverse(ApplicationDbContext context)
        { try { await Service(context).ReverseAsync(A, new(Guid.NewGuid(), collected[0].Id, "Race"), Actor); return true; } catch (InvalidOperationException) { return false; } }
        Assert.Equal(1, (await Task.WhenAll(Reverse(db), Reverse(second))).Count(x => x));
        Assert.Equal(0, (await Service(db).StatementAsync(A)).Net); Assert.Equal(2, await db.PlatformCollections.CountAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFailedInsertRollsBackAndAllowsCleanRetry() => WithDatabase(async (options, db) =>
    {
        var failure = new FailSave(); var optionsWithFailure = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(failure).Options;
        await using var writer = new ApplicationDbContext(optionsWithFailure); var input = Input();
        await Assert.ThrowsAsync<DbUpdateException>(() => Service(writer).CollectAsync(A, input, Actor));
        await writer.SaveChangesAsync(); Assert.Empty(await db.PlatformCollections.ToListAsync());
        var first = await Service(writer).CollectAsync(A, input, Actor); Assert.Single(await db.PlatformCollections.ToListAsync());
        Assert.Equal(1, await db.TenantSubscriptionChanges.CountAsync()); Assert.Empty(await db.PaymentEntries.IgnoreQueryFilters().ToListAsync());
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlLicenseRenewalWaitsForCollectionAndAnotherHotelsLedgerContinues() => WithDatabase(async (options, db) =>
    {
        await new TenantSubscriptionService(db, Clock).UpdateAsync(B, new(Today, Today.AddDays(30), 100, SubscriptionState.Active, 0, "B license"), Actor);
        var gate = new HoldSave();
        var heldOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(db.Database.GetConnectionString()).AddInterceptors(gate).Options;
        await using var held = new ApplicationDbContext(heldOptions);
        var input = Input(); var collection = Service(held).CollectAsync(A, input, Actor);
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var renewalContext = new ApplicationDbContext(options);
        var renewal = new TenantSubscriptionService(renewalContext, Clock).UpdateAsync(A,
            new(Today.AddDays(-1), Today.AddDays(90), 3000, SubscriptionState.Active, 1, "Concurrent renewal"), Actor);
        try
        {
            var waiting = false;
            for (var attempt = 0; attempt < 100 && !waiting; attempt++)
            {
                waiting = await db.Database.SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND wait_event='advisory') AS \"Value\"").SingleAsync();
                if (!waiting) await Task.Delay(25);
            }
            Assert.True(waiting); Assert.False(renewal.IsCompleted);
            await using var other = new ApplicationDbContext(options);
            await Service(other).CollectAsync(B, Input(), Actor).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { gate.Release.TrySetResult(); }
        var original = await collection.WaitAsync(TimeSpan.FromSeconds(10)); await renewal.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, original.SubscriptionRevision);
        Assert.Equal(original.Id, (await Service(db).CollectAsync(A, input, Actor)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(db).CollectAsync(A, Input(), Actor));
        Assert.Equal(2, await db.PlatformCollections.CountAsync());
    });

    private static async Task Seed(ApplicationDbContext db)
    {
        await LegacyTenantRows.InsertAsync(db, A, "billing-a", "A", isActive: true);
        await LegacyTenantRows.InsertAsync(db, B, "billing-b", "B", isActive: true);
        db.Users.Add(new ApplicationUser { Id = Actor, UserName = "billing@example.test", Email = "billing@example.test" }); await db.SaveChangesAsync();
        await new TenantSubscriptionService(db, Clock).UpdateAsync(A, new(Today.AddDays(-1), Today.AddDays(30), 1999.95m, SubscriptionState.Active, 0, "Initial"), Actor);
    }
    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> work, bool previousSchema = false)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = new ApplicationDbContext(options);
        try { await db.GetService<IMigrator>().MigrateAsync(previousSchema ? "20261026103647_AddPlatformSubscriptions" : null); await Seed(db); await work(options, db); }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "test", "Test"); public TenantRole? Role => null; public string? UserId => null;
    }
    private sealed class FailSave : SaveChangesInterceptor
    {
        private bool fail = true;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (fail) { fail = false; eventData.Context!.ChangeTracker.Entries<PlatformCollection>().Single().Entity.ActorName = new string('x', 451); }
            return base.SavingChangesAsync(eventData, result, ct);
        }
    }
    private sealed class HoldSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PlatformCollection>().Any(e => e.State == EntityState.Added))
            { Reached.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }
}
