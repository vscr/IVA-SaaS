using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

// 51. migration (AddChannexSoldRatePlans) yalnız ekler: RatePlans.SellOnChannels (NOT NULL DEFAULT false) ve kiracı kapsamlı
// ChannelRoomTypeRatePlans tablosu. Canlıdaki önceki sürüm (sütunu yazmayan INSERT) yeni şemada çalışır; geri alma satır kaybetmez.
public sealed class ChannexSoldRatePlanPostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task SoldRatePlanMigrationIsAdditiveTenantScopedAndRoundTripsWithoutLosingPlans()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var platform = new ApplicationDbContext(options);
        try
        {
            await platform.Database.MigrateAsync();
            Assert.False(platform.Database.HasPendingModelChanges());
            var migrations = platform.Database.GetMigrations().ToArray();
            Assert.EndsWith("_AddChannexSoldRatePlans", migrations[^1], StringComparison.Ordinal);
            Assert.Equal(51, migrations.Length);
            Assert.Equal(new[] { "RatePlans.SellOnChannels:boolean:NO:false" }, await SellColumnAsync(platform));
            Assert.Equal(new[]
            {
                "ChannelRoomTypeId:integer:NO", "CreateBaselineJson:text:YES", "CreatePending:boolean:NO", "CreateSignature:character varying:YES",
                "CreatedAt:timestamp without time zone:NO", "ExternalRatePlanId:character varying:YES", "Id:integer:NO", "MealType:character varying:YES",
                "RatePlanId:integer:NO", "TenantId:uuid:NO", "Title:character varying:YES", "UpdatedAt:timestamp without time zone:YES"
            }, await MappingColumnsAsync(platform));

            platform.Tenants.AddRange(new Tenant { Id = tenant, Slug = "sold-a", Name = "A", IsActive = true },
                new Tenant { Id = other, Slug = "sold-b", Name = "B", IsActive = true });
            await platform.SaveChangesAsync();
            // Önceki sürümün INSERT'ü SellOnChannels yazmaz: varsayılan false (OTA'da satılmaz).
            await platform.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"RatePlans\" (\"Name\", \"AdjustmentPercent\", \"NonRefundable\", \"IsActive\", \"SortOrder\", \"TenantId\", \"CreatedAt\") " +
                "VALUES ('Eski sürüm planı', -10, false, true, 0, {0}, now())", tenant);
            int typeId;
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var legacy = await hotel.RatePlans.SingleAsync();
                Assert.False(legacy.SellOnChannels);
                var sold = new RatePlan { Name = "Kahvaltı Dahil", AdjustmentPercent = 10, IsActive = true, SellOnChannels = true };
                hotel.RatePlans.Add(sold);
                var room = new Room { Name = "Oda", RoomCode = "101", Capacity = 2, BasePrice = 100, IsActive = true };
                var type = new ChannelRoomType { Code = "101", Title = "101", ExternalRoomTypeId = "room", ExternalRatePlanId = "standard",
                    Members = [new ChannelRoomTypeMember { Room = room, IsActive = true }] };
                hotel.ChannelConnections.Add(new ChannelConnection { ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test",
                    ApiBaseUrl = ChannexStagingClient.BaseUrl, Properties = [new ChannelPropertyMapping { ExternalPropertyId = Guid.NewGuid().ToString("D"),
                        PropertyName = "Test", RoomTypes = [type] }] });
                await hotel.SaveChangesAsync();
                typeId = type.Id;
                hotel.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = type.Id, RatePlanId = sold.Id,
                    ExternalRatePlanId = "sold", Title = "101 — Kahvaltı Dahil", MealType = "bed_and_breakfast" });
                await hotel.SaveChangesAsync();
                Assert.False((await hotel.ChannelRoomTypeRatePlans.SingleAsync()).CreatePending);
                // Aynı oda tipi + plan için ikinci eşleme yok (benzersiz indeks).
                hotel.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = type.Id, RatePlanId = sold.Id });
                await Assert.ThrowsAsync<DbUpdateException>(() => hotel.SaveChangesAsync());
            }
            // Başka kiracı ne eşlemeyi görür ne de o oda tipine eşleme yazabilir (bileşik yabancı anahtar).
            await using (var foreign = new ApplicationDbContext(options, new TestTenant(other)))
            {
                Assert.Empty(await foreign.ChannelRoomTypeRatePlans.ToListAsync());
                foreign.ChannelRoomTypeRatePlans.Add(new ChannelRoomTypeRatePlan { ChannelRoomTypeId = typeId, RatePlanId = 1 });
                await Assert.ThrowsAsync<DbUpdateException>(() => foreign.SaveChangesAsync());
            }

            // Geri alma: tablo ve sütun düşer, planlar kalır.
            await platform.GetService<IMigrator>().MigrateAsync(migrations[^2]);
            Assert.Empty(await SellColumnAsync(platform));
            Assert.Empty(await MappingColumnsAsync(platform));
            Assert.Equal(2, await platform.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM \"RatePlans\"").SingleAsync());

            await platform.GetService<IMigrator>().MigrateAsync();
            Assert.Empty(await platform.Database.GetPendingMigrationsAsync());
            await using (var hotel = new ApplicationDbContext(options, new TestTenant(tenant)))
            {
                var plans = await hotel.RatePlans.AsNoTracking().OrderBy(p => p.Id).ToListAsync();
                Assert.Equal(new[] { ("Eski sürüm planı", false), ("Kahvaltı Dahil", false) }, plans.Select(p => (p.Name, p.SellOnChannels)));
                Assert.Empty(await hotel.ChannelRoomTypeRatePlans.ToListAsync());
            }
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await platform.Database.EnsureDeletedAsync();
        }
    }

    private static Task<List<string>> SellColumnAsync(ApplicationDbContext db) => db.Database.SqlQueryRaw<string>(
        "SELECT table_name || '.' || column_name || ':' || data_type || ':' || is_nullable || ':' || coalesce(column_default, '') AS \"Value\" " +
        "FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'RatePlans' AND column_name = 'SellOnChannels'")
        .ToListAsync();

    private static async Task<List<string>> MappingColumnsAsync(ApplicationDbContext db) => (await db.Database.SqlQueryRaw<string>(
        "SELECT column_name || ':' || data_type || ':' || is_nullable AS \"Value\" " +
        "FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'ChannelRoomTypeRatePlans'")
        .ToListAsync()).Order(StringComparer.Ordinal).ToList();

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
