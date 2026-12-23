using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class TenantOnboardingTransactionTests
{
    private sealed class FailMembership : SaveChangesInterceptor
    {
        public bool Enabled;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Enabled && data.Context!.ChangeTracker.Entries<TenantMembership>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Injected membership failure");
            return ValueTask.FromResult(result);
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task OwnerAndHotelChangesCommitTogetherOrRollBackTogether()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var failure = new FailMembership();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(
            $"Host=localhost;Database={database};Username=postgres;Password=postgres").AddInterceptors(failure));
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<ApplicationDbContext>().AddDefaultTokenProviders();
        services.AddScoped<TenantCatalogService>();
        services.AddScoped<TenantOnboardingService>();
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var onboarding = scope.ServiceProvider.GetRequiredService<TenantOnboardingService>();
        try
        {
            await db.Database.MigrateAsync();
            var existing = new ApplicationUser { UserName = "existing@example.test", Email = "existing@example.test", FullName = "Original" };
            Assert.True((await users.CreateAsync(existing, "Original123!")).Succeeded);
            var hash = existing.PasswordHash;
            var stamp = existing.SecurityStamp;
            failure.Enabled = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => onboarding.CreateAsync("failed-old", "Hotel", existing.Email!, "", "Changed", linkExistingConfirmed: true));
            await Assert.ThrowsAsync<InvalidOperationException>(() => onboarding.CreateAsync("failed-new", "Hotel", "new@example.test", "Valid123!", "New"));
            Assert.Empty(await db.Tenants.ToListAsync());
            Assert.Empty(await db.TenantMemberships.ToListAsync());
            Assert.Null(await users.FindByEmailAsync("new@example.test"));
            var unchanged = await users.FindByEmailAsync(existing.Email!);
            Assert.Equal(hash, unchanged!.PasswordHash);
            Assert.Equal(stamp, unchanged.SecurityStamp);
            Assert.Equal("Original", unchanged.FullName);
            failure.Enabled = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => onboarding.CreateAsync("weak", "Hotel", "weak@example.test", "x", "Weak"));
            Assert.Empty(await db.Tenants.ToListAsync());

            // An EXISTING account is never linked silently: without confirmation, or with a typed password,
            // nothing is created on PostgreSQL either.
            var refused = await Assert.ThrowsAsync<ExistingOwnerAccountException>(() => onboarding.CreateAsync("linked", "Hotel", existing.Email!, "", "Ignored"));
            Assert.False(refused.PasswordProvided);
            Assert.True((await Assert.ThrowsAsync<ExistingOwnerAccountException>(() =>
                onboarding.CreateAsync("linked", "Hotel", existing.Email!, "Changed123!", "Ignored", linkExistingConfirmed: true))).PasswordProvided);
            Assert.Empty(await db.Tenants.ToListAsync());

            // Associating an EXISTING account after confirmation needs no password and preserves password,
            // security stamp and profile (nothing about the account changes — it is only linked as Owner).
            var linkedResult = await onboarding.CreateAsync("linked", "Hotel", existing.Email!, "", "Ignored", linkExistingConfirmed: true);
            Assert.False(linkedResult.CreatedNewUser);
            Assert.Empty(linkedResult.OtherHotels);
            Assert.Equal(linkedResult.Tenant.Id, (await db.TenantMemberships.SingleAsync(m => m.TenantId == linkedResult.Tenant.Id)).TenantId);
            var linked = (await users.FindByEmailAsync(existing.Email!))!;
            Assert.True(await users.CheckPasswordAsync(linked, "Original123!"));   // unchanged
            Assert.Equal("Original", linked.FullName);                             // profile unchanged
            Assert.Equal(hash, linked.PasswordHash);
            Assert.Equal(stamp, linked.SecurityStamp);

            // Creating a NEW account: the given password IS set and a new user is created.
            var newResult = await onboarding.CreateAsync("brand-new", "Hotel", "brand-new@example.test", "Fresh123!", "Fresh");
            Assert.True(newResult.CreatedNewUser);
            Assert.True(await users.CheckPasswordAsync((await users.FindByEmailAsync("brand-new@example.test"))!, "Fresh123!"));

            // A second hotel for the same account reports the first one as already linked.
            var second = await onboarding.CreateAsync("linked-two", "Hotel Two", existing.Email!, "", null, linkExistingConfirmed: true);
            Assert.Equal("linked", Assert.Single(second.OtherHotels).Slug);
            Assert.Equal(TenantRole.Owner, second.OtherHotels[0].Role);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
