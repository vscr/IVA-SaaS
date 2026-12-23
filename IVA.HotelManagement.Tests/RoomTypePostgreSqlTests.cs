using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class RoomTypePostgreSqlTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public async Task DefaultsPreserveOverridesAndNeverCrossTenants()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await using var setup = Db(options, a);
        try
        {
            await setup.Database.MigrateAsync();
            setup.Tenants.AddRange(new Tenant { Id = a, Slug = "hotel-a", Name = "A" },
                new Tenant { Id = b, Slug = "hotel-b", Name = "B" });
            setup.Languages.Add(new Language { Code = "en", Name = "English", NativeName = "English" });
            setup.Rooms.AddRange(
                new Room { RoomCode = "101", Name = "A1", Capacity = 2, BasePrice = 100 },
                new Room { RoomCode = "102", Name = "A2", Capacity = 2, BasePrice = 100 });
            await setup.SaveChangesAsync();
            var ids = await setup.Rooms.OrderBy(r => r.RoomCode).Select(r => r.Id).ToListAsync();
            var service = new RoomTypeService(setup, new RoomRepository(setup));
            var create = new RoomTypeEditDto { Name = "Suite", Capacity = 3, BaseGuestCount = 2,
                BasePrice = 200, BedLayout = "Double", RoomIds = ids,
                Translations = [new RoomTypeTranslationInput { LangCode = "en", Name = "Suite EN", BedLayout = "King bed" }] };
            var created = await service.SaveAsync(create, true);
            Assert.True(created.Success, created.Error);
            Assert.All(await setup.Rooms.ToListAsync(), r => Assert.Equal(200, r.BasePrice));
            setup.ChangeTracker.Clear();

            // 22.11.2026 fiyat sadeleştirme: fiyat her kayıtta tipin bütün odalarına yazılır (odada farklı girilmiş olsa da);
            // fiyat dışı alanda (alan m²) odaya özel değer korunur.
            var overrideRoom = await setup.Rooms.SingleAsync(r => r.RoomCode == "102");
            overrideRoom.BasePrice = 250;
            overrideRoom.AreaSqm = 40;
            await setup.SaveChangesAsync();
            setup.ChangeTracker.Clear();
            var edit = (await service.GetForEditAsync(created.Id!.Value))!;
            edit.BasePrice = 220;
            edit.AreaSqm = 30;
            edit.BedLayout = "Twin";
            edit.Translations.Single().BedLayout = "Twin beds";
            var edited = await service.SaveAsync(edit, false);
            Assert.True(edited.Success, edited.Error);
            Assert.Contains(edited.KeptRooms!, x => x.Contains("A2"));
            setup.ChangeTracker.Clear();
            Assert.Equal(220, (await setup.Rooms.SingleAsync(r => r.RoomCode == "101")).BasePrice);
            Assert.Equal(220, (await setup.Rooms.SingleAsync(r => r.RoomCode == "102")).BasePrice);
            Assert.Equal(30, (await setup.Rooms.SingleAsync(r => r.RoomCode == "101")).AreaSqm);
            Assert.Equal(40, (await setup.Rooms.SingleAsync(r => r.RoomCode == "102")).AreaSqm);
            Assert.All(await setup.RoomTranslations.ToListAsync(), tr => Assert.Equal("Twin beds", tr.BedLayout));

            await using var other = Db(options, b);
            other.Rooms.Add(new Room { RoomCode = "101", Name = "B1", Capacity = 2, BasePrice = 90 });
            await other.SaveChangesAsync();
            Assert.Empty(await new RoomTypeService(other, new RoomRepository(other)).GetAllAsync());
            var foreign = await new RoomTypeService(other, new RoomRepository(other)).SaveAsync(
                new RoomTypeEditDto { Name = "Suite", Capacity = 2, BasePrice = 100, RoomIds = [ids[0]] }, true);
            Assert.False(foreign.Success);
            Assert.Empty(await other.RoomTypes.ToListAsync());

            var ownRoomId = (await other.Rooms.SingleAsync()).Id;
            var ownType = await new RoomTypeService(other, new RoomRepository(other)).SaveAsync(
                new RoomTypeEditDto { Name = "Suite", Capacity = 2, BasePrice = 100, RoomIds = [ownRoomId] }, true);
            Assert.True(ownType.Success, ownType.Error); // Same type name is allowed in a different hotel.
            var roomService = new RoomService(new RoomRepository(other), other, null!);
            var roomForm = (await roomService.GetByIdAsync(ownRoomId))!;
            roomForm.RoomTypeId = created.Id;
            Assert.False((await roomService.UpdateRoomAsync(roomForm)).Success);
            Assert.False((await roomService.CreateRoomAsync(new RoomListDto
            {
                RoomCode = "102", Name = "B2", Capacity = 2, BaseGuestCount = 2,
                BasePrice = 100, IsActive = true, RoomTypeId = created.Id
            })).Success);
            await using (var forged = Db(options, b))
            {
                var room = await forged.Rooms.SingleAsync();
                room.RoomTypeId = created.Id;
                await Assert.ThrowsAsync<DbUpdateException>(() => forged.SaveChangesAsync());
            }

            var deleted = await service.DeleteAsync(created.Id.Value);
            Assert.True(deleted.Success, deleted.Error);
            setup.ChangeTracker.Clear();
            Assert.All(await setup.Rooms.ToListAsync(), r => Assert.Null(r.RoomTypeId));
            Assert.Equal(220, (await setup.Rooms.SingleAsync(r => r.RoomCode == "102")).BasePrice);
            Assert.Equal(40, (await setup.Rooms.SingleAsync(r => r.RoomCode == "102")).AreaSqm);
        }
        finally
        {
            if (!database.StartsWith("IVA_TenantIsolation_", StringComparison.Ordinal)) throw new InvalidOperationException("Invalid test database target.");
            await setup.Database.EnsureDeletedAsync();
        }
    }

    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid id) => new(options, new TestTenant(id));

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }
}
