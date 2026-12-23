using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class RoomFormTests
{
    private static readonly Guid A = Guid.NewGuid(), B = Guid.NewGuid();
    private static ApplicationDbContext Db(DbContextOptions<ApplicationDbContext> options, Guid? tenant = null) => new(options, new Scope(tenant ?? A));
    private static RoomFormService Service(ApplicationDbContext db) => new(db, new RoomService(new RoomRepository(db), db, null!));
    private static DbContextOptions<ApplicationDbContext> Memory() => new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static RoomListDto Form() => new() { RoomCode = "101", Name = "Synthetic suite", Capacity = 4, BaseGuestCount = 2,
        BasePrice = 1200.25m, ExtraGuestPrice = 35.75m, IsActive = true, Options = new() { EditExtras = true } };
    private static async Task<(Feature Feature, Feature Amenity, ExtraService Extra)> Catalog(ApplicationDbContext db)
    {
        var f = new Feature { Kind = FeatureKind.Feature, Translations = [new() { LanguageCode = "tr", Name = "Çift yatak" }] };
        var a = new Feature { Kind = FeatureKind.Amenity, Translations = [new() { LanguageCode = "tr", Name = "Kablosuz internet" }] };
        var e = new ExtraService { Name = "Transfer", PricingType = ExtraServicePricingType.FixedPerReservation };
        db.Features.AddRange(f, a); db.ExtraServices.Add(e); await db.SaveChangesAsync(); return (f, a, e);
    }
    private static void Select(RoomListDto form, (Feature Feature, Feature Amenity, ExtraService Extra) catalog)
    {
        form.Options!.Features = [new() { Id = catalog.Feature.Id, Selected = true, Quantity = 2 }, new() { Id = catalog.Amenity.Id, Selected = true, Quantity = 999 }];
        form.Options.Extras = [new() { Id = catalog.Extra.Id, Selected = true, Price = "12.35" }];
    }

    [Fact]
    public async Task CreateEditPreservesLinkIdentityOrderLegacyRowsAndInactiveSelections()
    {
        await using var db = Db(Memory()); var catalog = await Catalog(db); var service = Service(db);
        var form = Form(); Select(form, catalog); form.Description = new string('ğ', 4000);
        var created = await service.SaveAsync(form, true); Assert.True(created.Success, created.Error);
        var id = created.RoomId!.Value;
        var feature = await db.RoomFeatures.SingleAsync(f => f.FeatureId == catalog.Feature.Id);
        var linkId = feature.Id; var order = feature.SortOrder;
        Assert.Equal(1, (await db.RoomFeatures.SingleAsync(f => f.FeatureId == catalog.Amenity.Id)).Quantity);
        var extraId = (await db.RoomExtraServices.SingleAsync()).Id;
        db.RoomFeatures.Add(new() { RoomId = id, FeatureId = null, Quantity = 7, SortOrder = 99 });
        catalog.Feature.IsActive = false; catalog.Extra.IsActive = false; await db.SaveChangesAsync();
        var edit = (await service.LoadAsync(id))!; Assert.Null(typeof(RoomListDto).GetProperty("BreakfastPricePerPersonPerNight"));
        Assert.Equal("Çift yatak", edit.Options!.Features.Single(f => f.Id == catalog.Feature.Id).Name);
        edit.Options.Features.Single(f => f.Id == catalog.Feature.Id).Quantity = 3;
        edit.Options.Features.Single(f => f.Id == catalog.Amenity.Id).Selected = false;
        edit.Options.Extras.Single().Price = "55.20"; edit.Name = "Updated";
        Assert.True((await service.SaveAsync(edit, false)).Success);
        db.ChangeTracker.Clear(); feature = await db.RoomFeatures.SingleAsync(f => f.FeatureId != null);
        Assert.Equal(linkId, feature.Id); Assert.Equal(order, feature.SortOrder); Assert.Equal(3, feature.Quantity);
        Assert.Equal(7, (await db.RoomFeatures.SingleAsync(f => f.FeatureId == null)).Quantity);
        var extra = await db.RoomExtraServices.SingleAsync(); Assert.Equal(extraId, extra.Id); Assert.Equal(55.20m, extra.Price);
        Assert.Equal(new string('ğ', 4000), (await db.Rooms.SingleAsync()).Description);
        var remove = (await service.LoadAsync(id))!; remove.Options!.Features.Clear(); remove.Options.Extras.Clear();
        Assert.True((await service.SaveAsync(remove, false)).Success);
        Assert.Single(await db.RoomFeatures.ToListAsync()); Assert.Empty(await db.RoomExtraServices.ToListAsync());
    }

    [Theory]
    [InlineData("foreign-feature")] [InlineData("foreign-extra")] [InlineData("inactive-feature")] [InlineData("inactive-extra")]
    [InlineData("quantity")] [InlineData("duplicate")] [InlineData("negative")] [InlineData("precision")]
    [InlineData("mixed-decimal")] [InlineData("description")] [InlineData("capacity")] [InlineData("core-price")]
    public async Task InvalidOrForeignSelectionsNeverPartiallyCreateRoom(string invalid)
    {
        var options = Memory(); await using var db = Db(options); var catalog = await Catalog(db);
        await using var other = Db(options, B); var foreign = await Catalog(other);
        var form = Form(); Select(form, catalog);
        switch (invalid)
        {
            case "foreign-feature": form.Options!.Features[0].Id = foreign.Feature.Id; break;
            case "foreign-extra": form.Options!.Extras[0].Id = foreign.Extra.Id; break;
            case "inactive-feature": catalog.Feature.IsActive = false; await db.SaveChangesAsync(); break;
            case "inactive-extra": catalog.Extra.IsActive = false; await db.SaveChangesAsync(); break;
            case "quantity": form.Options!.Features[0].Quantity = 0; break;
            case "duplicate": form.Options!.Features.Add(form.Options.Features[0]); break;
            case "negative": form.Options!.Extras[0].Price = "-0.01"; break;
            case "precision": form.Options!.Extras[0].Price = "0.001"; break;
            case "mixed-decimal": form.Options!.Extras[0].Price = "1,000.25"; break;
            case "description": form.Description = new string('x', 4001); break;
            case "capacity": form.BaseGuestCount = 5; break;
            case "core-price": form.BasePrice = 12.345m; break;
        }
        Assert.False((await Service(db).SaveAsync(form, true)).Success);
        Assert.Empty(await db.Rooms.ToListAsync()); Assert.Empty(await db.RoomFeatures.ToListAsync()); Assert.Empty(await db.RoomExtraServices.ToListAsync());
        Assert.Empty(await other.Rooms.ToListAsync());
    }

    [Fact]
    public async Task ExtraPermissionLegacyOmissionAndForeignRoomCannotOverwriteAssignments()
    {
        var options = Memory(); await using var db = Db(options); var catalog = await Catalog(db); var form = Form(); Select(form, catalog);
        var service = Service(db); var id = (await service.SaveAsync(form, true)).RoomId!.Value;
        var edit = (await service.LoadAsync(id))!; edit.Name = "Forbidden";
        Assert.False((await service.SaveAsync(edit, false, false)).Success);
        Assert.Equal("Synthetic suite", (await db.Rooms.SingleAsync()).Name);
        edit.Options!.EditExtras = false; edit.Options.Extras.Clear(); edit.Name = "Allowed core";
        Assert.True((await service.SaveAsync(edit, false, false)).Success);
        Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
        edit = (await service.LoadAsync(id))!; edit.Options = null; edit.Name = "Legacy caller";
        Assert.True((await service.SaveAsync(edit, false, false)).Success);
        Assert.Equal(2, await db.RoomFeatures.CountAsync()); Assert.Single(await db.RoomExtraServices.ToListAsync());
        Assert.Equal(0m, (await db.Rooms.SingleAsync()).BreakfastPricePerPersonPerNight);
        await using var other = Db(options, B); Assert.Null(await Service(other).LoadAsync(id));
        Assert.False((await Service(other).SaveAsync(edit, false)).Success);
    }

    [Fact]
    public async Task StaleFormsCannotOverwriteCoreChangesOrLegacyAssignmentUpdates()
    {
        var options = Memory(); await using var db = Db(options); var catalog = await Catalog(db); var form = Form(); Select(form, catalog);
        var service = Service(db); var id = (await service.SaveAsync(form, true)).RoomId!.Value;
        var stale = (await service.LoadAsync(id))!;
        await using (var concurrent = Db(options))
        {
            var link = await concurrent.RoomFeatures.SingleAsync(f => f.FeatureId == catalog.Feature.Id);
            await new RoomFeatureAssignmentService(concurrent).UpdateQuantityAsync(link.Id, 4);
        }
        stale.Name = "Lost update"; Assert.False((await service.SaveAsync(stale, false)).Success);
        Assert.Equal(4, (await db.RoomFeatures.AsNoTracking().SingleAsync(f => f.FeatureId == catalog.Feature.Id)).Quantity);
        stale = (await service.LoadAsync(id))!;
        await using (var concurrent = Db(options))
        {
            var current = (await Service(concurrent).LoadAsync(id))!; current.Name = "Concurrent winner";
            Assert.True((await Service(concurrent).SaveAsync(current, false)).Success);
        }
        stale.Name = "Lost again"; Assert.False((await service.SaveAsync(stale, false)).Success);
        Assert.Equal("Concurrent winner", (await db.Rooms.AsNoTracking().SingleAsync()).Name);
    }

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlFinalAssignmentFailureRollsBackCoreAndAllowsCleanRetry() => WithDatabase(async (options, db) =>
    {
        var catalog = await Catalog(db); var form = Form(); Select(form, catalog);
        var id = (await Service(db).SaveAsync(form, true)).RoomId!.Value;
        var fail = new FailAssignmentSave();
        var failingOptions = new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(fail).Options;
        await using var writer = Db(failingOptions); var edit = (await Service(writer).LoadAsync(id))!;
        edit.Name = "Must rollback"; edit.Options!.Extras[0].Price = "99.99"; fail.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(writer).SaveAsync(edit, false));
        Assert.Empty(writer.ChangeTracker.Entries()); db.ChangeTracker.Clear();
        Assert.Equal("Synthetic suite", (await db.Rooms.SingleAsync()).Name);
        Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
        Assert.True((await Service(writer).SaveAsync(edit, false)).Success);
        db.ChangeTracker.Clear(); Assert.Equal("Must rollback", (await db.Rooms.SingleAsync()).Name);
        Assert.Equal(99.99m, (await db.RoomExtraServices.SingleAsync()).Price);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlGateProtectsBothEditorsAndIsScopedToHotel() => WithDatabase(async (options, db) =>
    {
        var catalog = await Catalog(db); var form = Form(); Select(form, catalog);
        var id = (await Service(db).SaveAsync(form, true)).RoomId!.Value;
        await using var owner = Db(options); await using var gate = new ChannexDatabaseLock(owner);
        await gate.AcquireAsync(CancellationToken.None);
        var edit = (await Service(db).LoadAsync(id))!;
        await Assert.ThrowsAsync<ChannexStagingException>(() => Service(db).SaveAsync(edit, false));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new RoomFeatureAssignmentService(db).UpdateQuantityAsync((db.RoomFeatures.First(f => f.FeatureId != null)).Id, 9));
        await Assert.ThrowsAsync<ChannexStagingException>(() => new ExtraServiceService(db).UpdateRoomAssignmentAsync((db.RoomExtraServices.First()).Id, 9));
        await using var other = Db(options, B); Assert.True((await Service(other).SaveAsync(Form(), true)).Success);
        Assert.Equal(12.35m, (await db.RoomExtraServices.SingleAsync()).Price);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public Task PostgreSqlGateRemainsHeldUntilFinalAssignmentsCommit() => WithDatabase(async (options, db) =>
    {
        var catalog = await Catalog(db); var form = Form(); Select(form, catalog);
        var id = (await Service(db).SaveAsync(form, true)).RoomId!.Value;
        var pause = new PauseAssignmentSave();
        await using var writer = Db(new DbContextOptionsBuilder<ApplicationDbContext>(options).AddInterceptors(pause).Options);
        var edit = (await Service(writer).LoadAsync(id))!; edit.Name = "Atomic winner"; edit.Options!.Extras[0].Price = "77.77";
        var saving = Service(writer).SaveAsync(edit, false);
        try
        {
            await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await using var competing = Db(options);
            await using var channex = new ChannexDatabaseLock(competing);
            await Assert.ThrowsAsync<ChannexStagingException>(() => channex.AcquireAsync(CancellationToken.None));
            var extraId = (await db.RoomExtraServices.SingleAsync()).Id;
            await Assert.ThrowsAsync<ChannexStagingException>(() => new ExtraServiceService(competing).UpdateRoomAssignmentAsync(extraId, 1));
            // Another connection sees neither the preliminary core write nor the pending assignment.
            Assert.Equal("Synthetic suite", (await competing.Rooms.AsNoTracking().SingleAsync()).Name);
            Assert.Equal(12.35m, (await competing.RoomExtraServices.AsNoTracking().SingleAsync()).Price);
            await using var other = Db(options, B); Assert.True((await Service(other).SaveAsync(Form(), true)).Success);
        }
        finally { pause.Release.TrySetResult(); }
        Assert.True((await saving).Success);
        db.ChangeTracker.Clear(); Assert.Equal("Atomic winner", (await db.Rooms.SingleAsync()).Name);
        Assert.Equal(77.77m, (await db.RoomExtraServices.SingleAsync()).Price);
        await using var after = Db(options); await using var released = new ChannexDatabaseLock(after); await released.AcquireAsync(CancellationToken.None);
    });

    [TenantDataIsolationTests.LocalSqlFact]
    public async Task PostgreSqlMigrationPreservesDescriptionsAndRefusesLossyRollback()
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = Db(options);
        try
        {
            var migrator = db.GetService<IMigrator>(); await migrator.MigrateAsync("20261026113244_AddPlatformCollections");
            await LegacyTenantRows.InsertAsync(db, A, "a", "A");
            var language = new Language { Code = "tr", Name = "Türkçe", IsActive = true };
            var room = new Room { RoomCode = "101", Name = "Synthetic", Description = new string('ğ', 500), BasePrice = 100 };
            db.Languages.Add(language); db.Rooms.Add(room); await db.SaveChangesAsync();
            db.RoomTranslations.Add(new() { RoomId = room.Id, LanguageId = language.Id, Name = "Synthetic", Description = room.Description }); await db.SaveChangesAsync();
            await migrator.MigrateAsync("20261026123634_ExpandRoomDescriptions"); Assert.Equal(41, (await db.Database.GetAppliedMigrationsAsync()).Count());
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(new string('ğ', 500), (await db.RoomTranslations.SingleAsync()).Description);
            room.Description = new string('ğ', 4000); (await db.RoomTranslations.SingleAsync()).Description = new string('ş', 4000); await db.SaveChangesAsync();
            await Assert.ThrowsAnyAsync<Exception>(() => migrator.MigrateAsync("20261026113244_AddPlatformCollections"));
            db.ChangeTracker.Clear(); Assert.Equal(41, (await db.Database.GetAppliedMigrationsAsync()).Count());
            Assert.Equal(new string('ğ', 4000), (await db.Rooms.SingleAsync()).Description);
            Assert.Equal(new string('ş', 4000), (await db.RoomTranslations.SingleAsync()).Description);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }

    private static async Task WithDatabase(Func<DbContextOptions<ApplicationDbContext>, ApplicationDbContext, Task> test)
    {
        var database = "IVA_TenantIsolation_" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql($"Host=localhost;Database={database};Username=postgres;Password=postgres").Options;
        await using var db = Db(options);
        try
        {
            await db.Database.MigrateAsync(); db.Tenants.AddRange(new Tenant { Id = A, Slug = "a", Name = "A" }, new Tenant { Id = B, Slug = "b", Name = "B" });
            await db.SaveChangesAsync(); await test(options, db);
        }
        finally { await db.Database.EnsureDeletedAsync(); }
    }
    private sealed record Scope(Guid Id) : ITenantContext
    {
        public bool IsResolved => true; public TenantIdentity Tenant => new(Id, "synthetic", "Synthetic");
        public TenantRole? Role => null; public string? UserId => null;
    }
    private sealed class FailAssignmentSave : SaveChangesInterceptor
    {
        public bool Fail { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Fail && data.Context!.ChangeTracker.Entries<RoomExtraService>().Any(e => e.State == EntityState.Modified))
            { Fail = false; throw new InvalidOperationException("Synthetic final assignment failure"); }
            return base.SavingChangesAsync(data, result, ct);
        }
    }
    private sealed class PauseAssignmentSave : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<RoomExtraService>().Any(e => e.State == EntityState.Modified))
            { Entered.TrySetResult(); await Release.Task.WaitAsync(ct); }
            return result;
        }
    }
}
