using System.Data.Common;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantPersonnelPostgreSqlTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OwnerCanManageOnlyPersonnelOfResolvedHotelWithoutChangingSharedIdentity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (db, users) = fixture.Services;
        var owner = await fixture.UserAsync("owner@a.test", "Owner", "Owner123!");
        var foreignOwner = await fixture.UserAsync("owner@b.test", "Other Owner", "Owner123!");
        var shared = await fixture.UserAsync("shared@test", "Original Profile", "Original123!");
        var agency = await fixture.UserAsync("agency@a.test", "Agency", "Agency123!");
        db.TenantMemberships.AddRange(
            new TenantMembership { TenantId = A, UserId = owner.Id, Role = TenantRole.Owner, IsActive = true },
            new TenantMembership { TenantId = B, UserId = foreignOwner.Id, Role = TenantRole.Owner, IsActive = true },
            new TenantMembership { TenantId = B, UserId = shared.Id, Role = TenantRole.Staff, IsActive = true },
            new TenantMembership { TenantId = A, UserId = agency.Id, Role = TenantRole.Agency, IsActive = true });
        await db.SaveChangesAsync();
        var service = fixture.Service(A, owner.Id);

        // Existing identities require an explicit link with no new password. Linking never edits the
        // shared account, and later role/activity changes leave the other hotel's membership intact.
        var hash = shared.PasswordHash;
        var stamp = shared.SecurityStamp;
        await Assert.ThrowsAnyAsync<Exception>(() => service.AddAsync(owner.Id, "Altered", shared.Email!, "Changed123!", TenantRole.Staff, true));
        await Assert.ThrowsAnyAsync<Exception>(() => service.AddAsync(owner.Id, "Altered", shared.Email!, null, TenantRole.Staff, false));
        Assert.False(await db.TenantMemberships.AnyAsync(m => m.TenantId == A && m.UserId == shared.Id));
        await service.AddAsync(owner.Id, "Altered", shared.Email!, null, TenantRole.Staff, true);
        Assert.Equal(hash, (await users.FindByIdAsync(shared.Id))!.PasswordHash);
        Assert.Equal(stamp, (await users.FindByIdAsync(shared.Id))!.SecurityStamp);
        Assert.Equal("Original Profile", (await users.FindByIdAsync(shared.Id))!.FullName);
        Assert.True(await users.CheckPasswordAsync(shared, "Original123!"));

        await service.SetRoleAsync(owner.Id, shared.Id, TenantRole.Administrator);
        await service.SetActiveAsync(owner.Id, shared.Id, false);
        Assert.Contains(await service.ListAsync(), m => m.UserId == shared.Id && m.Role == TenantRole.Administrator && !m.IsActive);
        Assert.Equal(TenantRole.Staff, (await db.TenantMemberships.SingleAsync(m => m.TenantId == B && m.UserId == shared.Id)).Role);
        Assert.True((await db.TenantMemberships.SingleAsync(m => m.TenantId == B && m.UserId == shared.Id)).IsActive);
        await service.SetActiveAsync(owner.Id, shared.Id, true);
        await using (var verify = fixture.FreshDb())
            Assert.True((await verify.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == shared.Id)).IsActive);

        await service.AddAsync(owner.Id, "New Staff", "newstaff@a.test", "NewStaff123!", TenantRole.Staff, false);
        var created = (await users.FindByEmailAsync("newstaff@a.test"))!;
        Assert.True(await users.CheckPasswordAsync(created, "NewStaff123!"));
        Assert.Contains(await service.ListAsync(), m => m.UserId == created.Id && m.Role == TenantRole.Staff && m.IsActive);
        Assert.DoesNotContain(await service.ListAsync(), m => m.UserId == foreignOwner.Id || m.UserId == agency.Id);

        // Role values and target identifiers are hostile input, not trusted because a form rendered them.
        await Assert.ThrowsAnyAsync<Exception>(() => service.AddAsync(owner.Id, "Bad", "bad@a.test", "Good123!", TenantRole.Owner, false));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetRoleAsync(owner.Id, shared.Id, TenantRole.Agency));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetRoleAsync(owner.Id, owner.Id, TenantRole.Staff));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetActiveAsync(owner.Id, owner.Id, false));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetRoleAsync(owner.Id, agency.Id, TenantRole.Staff));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetActiveAsync(owner.Id, agency.Id, false));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetRoleAsync(owner.Id, foreignOwner.Id, TenantRole.Staff));
        await Assert.ThrowsAnyAsync<Exception>(() => service.SetActiveAsync(owner.Id, foreignOwner.Id, false));
        Assert.Equal(TenantRole.Owner, (await db.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == owner.Id)).Role);
        Assert.True((await db.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == owner.Id)).IsActive);

        // Another writer can make a formerly mutable target an Agency membership. The update's
        // SQL predicate must reject it even while this request still tracks the old Staff row.
        await using (var other = fixture.FreshDb())
        {
            var target = await other.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == created.Id);
            target.Role = TenantRole.Agency;
            await other.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetActiveAsync(owner.Id, created.Id, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetRoleAsync(owner.Id, created.Id, TenantRole.Staff));
        await using (var verify = fixture.FreshDb())
        {
            var target = await verify.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == created.Id);
            Assert.Equal(TenantRole.Agency, target.Role);
            Assert.True(target.IsActive);
        }

        var staffContext = fixture.Service(A, shared.Id, TenantRole.Staff);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => staffContext.ListAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => staffContext.SetActiveAsync(shared.Id, created.Id, false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SetActiveAsync(foreignOwner.Id, created.Id, false));
        (await db.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == owner.Id)).IsActive = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task FailedMembershipInsertRollsBackNewIdentityAccount()
    {
        var fail = new FailMembershipInsert();
        await using var fixture = await Fixture.CreateAsync(fail);
        var (db, users) = fixture.Services;
        var owner = await fixture.UserAsync("owner@a.test", "Owner", "Owner123!");
        db.TenantMemberships.Add(new TenantMembership { TenantId = A, UserId = owner.Id, Role = TenantRole.Owner, IsActive = true });
        await db.SaveChangesAsync();
        fail.Enabled = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service(A, owner.Id)
            .AddAsync(owner.Id, "Orphan", "orphan@a.test", "Orphan123!", TenantRole.Staff, false));

        // Use a fresh context: the failed request's change tracker can still hold an inserted user.
        await using var verify = fixture.FreshDb();
        Assert.False(await verify.Users.AnyAsync(u => u.NormalizedEmail == "ORPHAN@A.TEST"));
        Assert.False(await verify.TenantMemberships.AnyAsync(m => m.TenantId == A && m.User.Email == "orphan@a.test"));
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OwnerRevokedAfterInitialCheckCannotAddMembership()
    {
        var observed = new FirstMembershipRead();
        await using var fixture = await Fixture.CreateAsync(observed);
        var (db, _) = fixture.Services;
        var owner = await fixture.UserAsync("owner@a.test", "Owner", "Owner123!");
        var target = await fixture.UserAsync("target@b.test", "Target", "Target123!");
        db.TenantMemberships.AddRange(
            new TenantMembership { TenantId = A, UserId = owner.Id, Role = TenantRole.Owner, IsActive = true },
            new TenantMembership { TenantId = B, UserId = target.Id, Role = TenantRole.Staff, IsActive = true });
        await db.SaveChangesAsync();

        await using var other = fixture.FreshDb();
        await using var transfer = await other.Database.BeginTransactionAsync();
        var ownerMembership = await other.TenantMemberships.SingleAsync(m => m.TenantId == A && m.UserId == owner.Id);
        ownerMembership.IsActive = false;
        await other.SaveChangesAsync(); // Holds the Owner row lock; the old active value remains visible.

        observed.Enabled = true;
        var add = fixture.Service(A, owner.Id).AddAsync(owner.Id, "Ignored", target.Email!, null,
            TenantRole.Staff, true);
        await observed.Read.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Add's first permission query saw the old active Owner. Commit the revocation before its
        // transaction can acquire the row lock and recheck; no A membership may be inserted.
        await transfer.CommitAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => add);
        await using var verify = fixture.FreshDb();
        Assert.False(await verify.TenantMemberships.AnyAsync(m => m.TenantId == A && m.UserId == target.Id));
        Assert.True(await verify.TenantMemberships.AnyAsync(m => m.TenantId == B && m.UserId == target.Id && m.IsActive));
    }

    private sealed class FirstMembershipRead : DbCommandInterceptor
    {
        public bool Enabled;
        public TaskCompletionSource Read { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Enabled && command.CommandText.Contains("TenantMemberships", StringComparison.Ordinal))
            {
                Enabled = false;
                Read.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailMembershipInsert : SaveChangesInterceptor
    {
        public bool Enabled;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Enabled && data.Context!.ChangeTracker.Entries<TenantMembership>()
                    .Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Injected membership failure");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string database;
        private readonly ServiceProvider provider;
        private readonly AsyncServiceScope scope;
        private readonly DbContextOptions<ApplicationDbContext> options;
        public (ApplicationDbContext Db, UserManager<ApplicationUser> Users) Services { get; }

        private Fixture(string database, ServiceProvider provider, AsyncServiceScope scope,
            DbContextOptions<ApplicationDbContext> options)
        {
            this.database = database;
            this.provider = provider;
            this.scope = scope;
            this.options = options;
            Services = (scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
                scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>());
        }

        public static async Task<Fixture> CreateAsync(IInterceptor? interceptor = null)
        {
            var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
            var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres");
            if (interceptor != null) optionsBuilder.AddInterceptors(interceptor);
            var options = optionsBuilder.Options;
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataProtection();
            services.AddScoped(_ => new ApplicationDbContext(options));
            services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>();
            var provider = services.BuildServiceProvider();
            var scope = provider.CreateAsyncScope();
            var fixture = new Fixture(database, provider, scope, options);
            var db = fixture.Services.Db;
            await db.Database.MigrateAsync();
            db.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "Hotel A", IsActive = true },
                new Tenant { Id = B, Slug = "b", Name = "Hotel B", IsActive = true });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task<ApplicationUser> UserAsync(string email, string name, string password)
        {
            var user = new ApplicationUser { UserName = email, Email = email, FullName = name };
            Assert.True((await Services.Users.CreateAsync(user, password)).Succeeded);
            return user;
        }

        public TenantPersonnelService Service(Guid tenantId, string actorId, TenantRole role = TenantRole.Owner) =>
            new(Services.Db, Services.Users, new TestContext(tenantId, actorId, role));

        public ApplicationDbContext FreshDb() => new(options);

        public async ValueTask DisposeAsync()
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await scope.DisposeAsync();
            await using (var cleanup = FreshDb()) await cleanup.Database.EnsureDeletedAsync();
            await provider.DisposeAsync();
        }
    }

    private sealed record TestContext(Guid Id, string ActorId, TenantRole TenantRole) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => TenantRole;
        public string? UserId => ActorId;
    }
}
