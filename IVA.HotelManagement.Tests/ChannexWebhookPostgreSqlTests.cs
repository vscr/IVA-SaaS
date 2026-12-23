using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexWebhookPostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task MigrationDefaultsExistingTenantsToDisabledAndKeepsActivationIsolated()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenantA = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        await using var platform = new ApplicationDbContext(options);
        try
        {
            var migrations = (await platform.Database.GetPendingMigrationsAsync()).ToArray();
            var webhookIndex = Array.FindIndex(migrations,
                m => m.EndsWith("_AddPlatformChannexWebhookControl", StringComparison.Ordinal));
            Assert.True(webhookIndex > 0);
            await platform.GetService<IMigrator>().MigrateAsync(migrations[webhookIndex - 1]);

            // Insert against the pre-migration schema so this is a real backfill/default test.
            await platform.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tenants" ("Id", "Slug", "Name", "IsActive", "CreatedAt", "TimeZoneId", "AllowedModulesJson")
                VALUES ({tenantA}, {"hotel-a"}, {"Hotel A"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"}),
                       ({tenantB}, {"hotel-b"}, {"Hotel B"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"})
                """);

            await platform.Database.MigrateAsync();
            platform.ChangeTracker.Clear();
            var existing = await platform.Tenants.OrderBy(t => t.Slug).ToListAsync();
            Assert.All(existing, t => Assert.False(t.ChannexWebhookEnabled));
            Assert.All(existing, t => Assert.Null(t.ChannexWebhookExternalId));

            var first = existing.Single(t => t.Id == tenantA);
            first.ChannexWebhookEnabled = true;
            first.ChannexWebhookExternalId = "11111111-1111-4111-8111-111111111111";
            first.ChannexWebhookPropertyId = "22222222-2222-4222-8222-222222222222";
            await platform.SaveChangesAsync();
            platform.ChangeTracker.Clear();

            Assert.True((await platform.Tenants.SingleAsync(t => t.Id == tenantA)).ChannexWebhookEnabled);
            Assert.False((await platform.Tenants.SingleAsync(t => t.Id == tenantB)).ChannexWebhookEnabled);
            Assert.Null((await platform.Tenants.SingleAsync(t => t.Id == tenantB)).ChannexWebhookExternalId);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid test database target.");
            await platform.Database.EnsureDeletedAsync();
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task WebhookActivationIsRecheckedWhileTenantLockIsHeld()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenantId = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        await using var setup = new ApplicationDbContext(options);
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.Add(new Tenant
            {
                Id = tenantId, Slug = "lock-test", Name = "Lock Test", IsActive = true,
                ChannexWebhookEnabled = false
            });
            await setup.SaveChangesAsync();

            await using var workerDb = Db(options, tenantId);
            var runtime = new ChannexRuntime(workerDb, null!, null!, null!, null!);
            var checkedAfterLock = false;
            await runtime.ReceiveBookingWebhookAsync(async ct =>
            {
                checkedAfterLock = true;
                await using var competingDb = Db(options, tenantId);
                await using var competingLock = new ChannexDatabaseLock(competingDb);
                await Assert.ThrowsAsync<ChannexStagingException>(() => competingLock.AcquireAsync(ct));
                return await workerDb.Tenants.AsNoTracking()
                    .Where(t => t.Id == tenantId).Select(t => t.ChannexWebhookEnabled).SingleAsync(ct);
            }, default);

            Assert.True(checkedAfterLock);
            // Null runtime collaborators were deliberately safe: disabled state prevented feed processing.
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal))
                throw new InvalidOperationException("Invalid test database target.");
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenantId) =>
        new(options, new TestContext(tenantId));

    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
