using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers.Admin;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class ChannexRoomTypePostgreSqlTests
{
    [Fact]
    public async Task RestrictionActionsRejectForeignRoomTypeAndOverlappingDates()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var tenantA = SingleTenantCompatibility.TenantId;
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        var propertyA = Guid.NewGuid().ToString();
        var propertyB = Guid.NewGuid().ToString();
        // Relative date: the fixed 01.11.2026 made the "overlapping" rule end in the past from 06.11.2026 on, so the
        // controller rejected it as a past rule before the overlap check ran.
        var from = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30);
        int typeAId, typeBId, ruleBId;
        await using (var a = Db(options, tenantA))
        {
            a.ChannelConnections.Add(new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                DisplayName = "A", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                Properties = [new ChannelPropertyMapping { ExternalPropertyId = propertyA, PropertyName = "A",
                    RoomTypes = [new ChannelRoomType { Code = "standard", Title = "Standard A",
                        ExternalRoomTypeId = Guid.NewGuid().ToString(), ExternalRatePlanId = Guid.NewGuid().ToString() }] }] });
            await a.SaveChangesAsync();
            typeAId = (await a.ChannelRoomTypes.SingleAsync()).Id;
            a.ChannelStayRestrictions.Add(new ChannelStayRestriction { ChannelRoomTypeId = typeAId,
                StartDate = from, EndDate = from.AddDays(3), MinStayArrival = 2 });
            await a.SaveChangesAsync();
        }
        await using (var b = Db(options, tenantB))
        {
            b.ChannelConnections.Add(new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                DisplayName = "B", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                Properties = [new ChannelPropertyMapping { ExternalPropertyId = propertyB, PropertyName = "B",
                    RoomTypes = [new ChannelRoomType { Code = "standard", Title = "Standard B",
                        ExternalRoomTypeId = Guid.NewGuid().ToString(), ExternalRatePlanId = Guid.NewGuid().ToString() }] }] });
            await b.SaveChangesAsync();
            typeBId = (await b.ChannelRoomTypes.SingleAsync()).Id;
            var rule = new ChannelStayRestriction { ChannelRoomTypeId = typeBId,
                StartDate = from, EndDate = from, MinStayArrival = 3 };
            b.ChannelStayRestrictions.Add(rule);
            await b.SaveChangesAsync();
            ruleBId = rule.Id;
        }
        await using (var a = Db(options, tenantA))
        {
            var controller = BuildController(a, propertyA);
            await controller.SaveRestriction(typeBId, 0, from.AddDays(5), from.AddDays(5), 4, false, false, default);
            Assert.Contains("bulunamadı", controller.TempData["ChannexError"] as string);
            await controller.SaveRestriction(typeAId, 0, from.AddDays(2), from.AddDays(4), 4, false, false, default);
            Assert.Contains("çakışan", controller.TempData["ChannexError"] as string);
            await controller.DeleteRestriction(typeAId, ruleBId, default);
            Assert.Contains("bulunamadı", controller.TempData["ChannexError"] as string);
            Assert.Single(await a.ChannelStayRestrictions.ToListAsync());
        }
        await using (var b = Db(options, tenantB))
            Assert.Single(await b.ChannelStayRestrictions.ToListAsync());
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SaleHoldRewritesOnlyItsTenantsQueuedAvailability()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenantA = SingleTenantCompatibility.TenantId;
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        const string roomTypeId = "22222222-2222-4222-8222-222222222222";
        var today = new ChannexOptions().Today.ToString("yyyy-MM-dd");
        var batch = new ChannexAriBatch("availability", [new Dictionary<string, object>
        {
            ["property_id"] = "11111111-1111-1111-1111-111111111111", ["room_type_id"] = roomTypeId,
            ["date_from"] = today, ["date_to"] = today, ["availability"] = 2L
        }]);
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            platform.Tenants.AddRange(new Tenant { Id = tenantA, Slug = "sale-a", Name = "Sale A", IsActive = true },
                new Tenant { Id = tenantB, Slug = "sale-b", Name = "Sale B", IsActive = true });
            await platform.SaveChangesAsync();
            int connectionAId, connectionBId;
            await using (var seedA = Db(options, tenantA))
            {
                var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                    DisplayName = "A", ApiBaseUrl = ChannexStagingClient.BaseUrl };
                seedA.ChannelConnections.Add(connection);
                await seedA.SaveChangesAsync();
                connectionAId = connection.Id;
                seedA.ChannelSyncIssues.Add(new ChannelSyncIssue { ChannelConnectionId = connection.Id, IssueType = "sale_hold",
                    ExternalReference = roomTypeId, Message = "unsafe occupancy pricing" });
                seedA.ChannelSyncOutbox.Add(new ChannelSyncOutbox { ChannelConnectionId = connection.Id,
                    Operation = ChannelSyncOperation.Availability, IdempotencyKey = "a-positive",
                    PayloadJson = JsonSerializer.Serialize(batch), AvailableAt = DateTime.UtcNow.AddSeconds(-1) });
                await seedA.SaveChangesAsync();
            }
            await using (var seedB = Db(options, tenantB))
            {
                var connection = new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode,
                    DisplayName = "B", ApiBaseUrl = ChannexStagingClient.BaseUrl };
                seedB.ChannelConnections.Add(connection);
                await seedB.SaveChangesAsync();
                connectionBId = connection.Id;
                seedB.ChannelSyncOutbox.Add(new ChannelSyncOutbox { ChannelConnectionId = connection.Id,
                    Operation = ChannelSyncOperation.Availability, IdempotencyKey = "b-positive",
                    PayloadJson = JsonSerializer.Serialize(batch), AvailableAt = DateTime.UtcNow.AddSeconds(-1) });
                await seedB.SaveChangesAsync();
            }

            var sent = new List<int>();
            using var http = new HttpClient(new AvailabilityCaptureHandler(sent));
            await using (var dbA = Db(options, tenantA))
            {
                var service = new ChannexSyncService(dbA, new ChannexStagingClient(http), Options.Create(new ChannexOptions { ApiKey = "test-key" }));
                await service.SendPendingAsync(await dbA.ChannelConnections.SingleAsync(), default);
                Assert.Equal([0], sent);
                Assert.Equal(ChannelSyncStatus.Completed, (await dbA.ChannelSyncOutbox.SingleAsync(j => j.Operation == ChannelSyncOperation.Availability)).Status);
                Assert.Equal(connectionAId, (await dbA.ChannelSyncIssues.SingleAsync()).ChannelConnectionId);
            }
            await using (var dbB = Db(options, tenantB))
            {
                Assert.Empty(await dbB.ChannelSyncIssues.ToListAsync());
                Assert.Equal(ChannelSyncStatus.Pending, (await dbB.ChannelSyncOutbox.SingleAsync(j => j.Operation == ChannelSyncOperation.Availability)).Status);
                var service = new ChannexSyncService(dbB, new ChannexStagingClient(http), Options.Create(new ChannexOptions { ApiKey = "test-key" }));
                await service.SendPendingAsync(await dbB.ChannelConnections.SingleAsync(), default);
                Assert.Equal([0, 2], sent);
                Assert.Equal(connectionBId, (await dbB.ChannelSyncOutbox.SingleAsync(j => j.Operation == ChannelSyncOperation.Availability)).ChannelConnectionId);
            }
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private sealed class AvailabilityCaptureHandler(List<int> sent) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/availability", request.RequestUri!.AbsolutePath);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            sent.Add(body["values"]![0]!["availability"]!.GetValue<int>());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"data\":{}}") };
        }
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task AggregationMigrationBackfillsRemoteIdsAndKeepsCodeUniquePerTenant()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenantA = SingleTenantCompatibility.TenantId;
        var tenantB = Guid.Parse("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb");
        const string remoteRoomA = "22222222-2222-2222-2222-222222222222";
        const string remoteRateA = "33333333-3333-3333-3333-333333333333";
        const string remoteRoomB = "44444444-4444-4444-4444-444444444444";
        const string remoteRateB = "55555555-5555-5555-5555-555555555555";

        await using var platform = new ApplicationDbContext(options);
        try
        {
            var migrations = (await platform.Database.GetPendingMigrationsAsync()).ToArray();
            var aggregationIndex = Array.FindIndex(migrations, m => m.EndsWith("_AddChannelRoomTypeAggregation", StringComparison.Ordinal));
            Assert.True(aggregationIndex > 0);
            await platform.GetService<IMigrator>().MigrateAsync(migrations[aggregationIndex - 1]);
            // The database is intentionally on an older schema; avoid inserting through the current
            // Tenant model, which also contains columns introduced by later migrations.
            await platform.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tenants" ("Id", "Slug", "Name", "IsActive", "CreatedAt", "TimeZoneId", "AllowedModulesJson")
                VALUES ({tenantA}, {"hotel-a"}, {"Hotel A"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"}),
                       ({tenantB}, {"hotel-b"}, {"Hotel B"}, {true}, {DateTime.UtcNow}, {"Europe/Istanbul"}, {"[]"})
                """);

            await SeedLegacyAsync(options, tenantA, "property-a", remoteRoomA, remoteRateA);
            await SeedLegacyAsync(options, tenantB, "property-b", remoteRoomB, remoteRateB);
            await platform.Database.MigrateAsync();

            await using var dbA = Db(options, tenantA);
            await using var dbB = Db(options, tenantB);
            var typeA = await dbA.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
            var typeB = await dbB.ChannelRoomTypes.Include(t => t.Members).SingleAsync();
            Assert.Equal("101", typeA.Code);
            Assert.Equal("101", typeB.Code); // same local code is valid in a different tenant
            Assert.Equal(remoteRoomA, typeA.ExternalRoomTypeId);
            Assert.Equal(remoteRateA, typeA.ExternalRatePlanId);
            Assert.Equal(remoteRoomB, typeB.ExternalRoomTypeId);
            Assert.Equal(remoteRateB, typeB.ExternalRatePlanId);
            Assert.Single(typeA.Members);
            Assert.Single(typeB.Members);
            Assert.Empty(await dbA.ChannelRoomMappings.ToListAsync());
            Assert.Empty(await dbB.ChannelRoomMappings.ToListAsync());

            dbA.ChannelRoomTypes.Add(new ChannelRoomType
            {
                ChannelPropertyMappingId = typeA.ChannelPropertyMappingId,
                Code = "101", Title = "Duplicate", IsActive = true
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => dbA.SaveChangesAsync());
            dbA.ChangeTracker.Clear();
            Assert.Single(await dbA.ChannelRoomTypes.ToListAsync());
            Assert.Single(await dbB.ChannelRoomTypes.ToListAsync());
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static async Task SeedLegacyAsync(DbContextOptions<ApplicationDbContext> options, Guid tenantId,
        string propertyId, string remoteRoomId, string remoteRateId)
    {
        await using var db = Db(options, tenantId);
        // This test intentionally runs before later room migrations. Insert with the historical
        // column set, then attach only the key for the channel mapping relationship.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Rooms" ("TenantId", "RoomCode", "Name", "Capacity", "BasePrice", "IsActive",
                "BaseGuestCount", "ExtraGuestPrice", "BreakfastPricePerPersonPerNight", "CreatedAt")
            VALUES ({tenantId}, {"101"}, {"Standart"}, {2}, {100m}, {true}, {2}, {0m}, {0m}, {DateTime.UtcNow})
            """);
        var roomId = await db.Database.SqlQueryRaw<int>(
            "SELECT \"Id\" AS \"Value\" FROM \"Rooms\" WHERE \"TenantId\" = {0} AND \"RoomCode\" = '101'", tenantId).SingleAsync();
        var room = new Room { Id = roomId, TenantId = tenantId };
        db.Rooms.Attach(room);
        db.ChannelConnections.Add(new ChannelConnection
        {
            ProviderCode = ChannexStagingMappingService.ProviderCode,
            DisplayName = "Legacy " + propertyId,
            ApiBaseUrl = ChannexStagingClient.BaseUrl,
            Properties =
            [
                new ChannelPropertyMapping
                {
                    ExternalPropertyId = propertyId, PropertyName = propertyId,
                    RoomMappings =
                    [
                        new ChannelRoomMapping
                        {
                            Room = room, ExternalRoomTypeId = remoteRoomId,
                            RatePlanMappings =
                            [
                                new ChannelRatePlanMapping
                                {
                                    LocalRatePlanCode = "STANDARD", ExternalRatePlanId = remoteRateId,
                                    DisplayName = "IVA STANDARD 101", IsActive = true
                                }
                            ]
                        }
                    ]
                }
            ]
        });
        await db.SaveChangesAsync();
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PendingTypeSurvivesManualDeleteAndAutomaticCleanup()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenant = SingleTenantCompatibility.TenantId;
        const string propertyId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            int pendingId, memberId;
            await using (var seed = Db(options, tenant))
            {
                seed.Tenants.Add(new Tenant { Id = tenant, Slug = "compat", Name = "Compat", IsActive = true });
                var room = new Room { RoomCode = "201", Name = "Oda 201", Capacity = 2, BaseGuestCount = 2, BasePrice = 100, IsActive = true };
                var pending = new ChannelRoomType
                {
                    Code = "pending", Title = "Belirsiz", IsActive = true, RoomTypeCreatePending = true,
                    RoomTypeCreateBaselineJson = "[]", RoomTypeCreateSignature = "Belirsiz12"
                };
                var withMember = new ChannelRoomType { Code = "201", Title = "Oda 201", IsActive = true,
                    Members = [new ChannelRoomTypeMember { Room = room, IsActive = true }] };
                seed.ChannelConnections.Add(new ChannelConnection
                {
                    ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test", ApiBaseUrl = ChannexStagingClient.BaseUrl,
                    Properties = [new ChannelPropertyMapping { ExternalPropertyId = propertyId, PropertyName = "Test", RoomTypes = [pending, withMember] }]
                });
                await seed.SaveChangesAsync();
                pendingId = pending.Id;
                memberId = withMember.Members.Single().Id;
            }

            await using var db = Db(options, tenant);
            var controller = BuildController(db, propertyId);

            // Manual delete of an ambiguous (pending) type is blocked so its evidence is not lost.
            await controller.DeleteRoomType(pendingId, default);
            Assert.NotNull(controller.TempData["ChannexError"]);
            db.ChangeTracker.Clear();
            Assert.NotNull(await db.ChannelRoomTypes.SingleOrDefaultAsync(t => t.Id == pendingId));

            // Emptying another type triggers automatic cleanup; the pending type must still survive it.
            await controller.RemoveRoomTypeMember(memberId, default);
            db.ChangeTracker.Clear();
            var remaining = await db.ChannelRoomTypes.ToListAsync();
            Assert.Single(remaining);
            Assert.Equal(pendingId, remaining[0].Id);
            Assert.True(remaining[0].RoomTypeCreatePending);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException();
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static ChannexController BuildController(ApplicationDbContext db, string propertyId)
    {
        var client = new ChannexStagingClient(new HttpClient(new ThrowingHandler()));
        var opt = Options.Create(new ChannexOptions { ApiKey = "test-key", PropertyId = propertyId });
        var sync = new ChannexSyncService(db, client, opt);
        var bookings = new ChannexBookingService(db, client, new EphemeralDataProtectionProvider(),
            new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext()));
        var store = new TenantIntegrationStore(db, new EphemeralDataProtectionProvider());
        var guard = new ChannexRuntimeGuard(db, store, new ConfigurationBuilder().Build(), new TestContext(db.CurrentTenantId));
        var runtime = new ChannexRuntime(db, sync, bookings, client, guard);
        var httpContext = new DefaultHttpContext();
        return new ChannexController(db, sync, runtime, bookings, store,
            new ChannexReadbackDetailsCache(new TenantMemoryCache(new MemoryCache(new MemoryCacheOptions()), SingleTenantCompatibility.CreateContext())))
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new NullTempDataProvider())
        };
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("Delete/cleanup must not call the Channex API.");
    }

    private sealed class NullTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object?> LoadTempData(HttpContext context) => new Dictionary<string, object?>();
        public void SaveTempData(HttpContext context, IDictionary<string, object?> values) { }
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid tenantId) =>
        new(options, new TestContext(tenantId));

    private sealed record TestContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test Hotel");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }
}
