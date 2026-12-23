using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace IVA.HotelManagement.Tests;

// When Channex does not keep a new per_person plan's occupancy options, retain its immutable sell_mode,
// open an obp_conversion issue, and withhold prices until a reviewed retry succeeds.
public sealed class ChannexObpFallbackTests
{
    private const string PropertyId = "11111111-1111-1111-1111-111111111111";
    private const string RoomTypeId = "22222222-2222-4222-8222-222222222222";
    private const string PlanId = "cc28ee66-a14e-4621-a1d0-189dc6a22a9c";
    private const string Title = "Standart Oda";
    private const string PlanTitle = "IVA STANDARD 101";

    // ---------- AT2-H1-1 fallback ----------
    [Fact]
    public async Task RefusedOptionsKeepPerPersonAndOpenAnIssue()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        var service = Service(db, channex);

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.StartsWith($"{Title}: Channex kişi başı fiyat seçeneklerini tutmadı. Gönderilen: per_person, kişi seçenekleri 1-4, primary 2; " +
            "yazma yanıtı: per_person, kişi seçenekleri 2, primary 2; geri okunan: per_person, kişi seçenekleri 2, primary 2.", error.Message);
        Assert.Contains("Sell mode değiştirilemez", error.Message);
        var planWrites = channex.Writes.Where(w => w.Path == $"rate_plans/{PlanId}").ToList();
        Assert.Single(planWrites);
        Assert.Equal("per_person", planWrites[0].Body["rate_plan"]!["sell_mode"]!.GetValue<string>());
        Assert.Equal(new[] { 1, 2, 3, 4 }, Occupancies(planWrites[0].Body));
        Assert.DoesNotContain(channex.Writes, w => w.Method == "POST");
        AssertShape(channex.Plans[PlanId], "per_person", 2);

        db.ChangeTracker.Clear();
        var issue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        Assert.Equal((PlanId, false), (issue.ExternalReference, issue.IsResolved));
        var type = await db.ChannelRoomTypes.SingleAsync();
        Assert.Equal((PlanId, false, false), (type.ExternalRatePlanId, type.RoomTypeCreatePending, type.RatePlanCreatePending));
        Assert.Equal("[]", (await db.ChannexSyncStates.SingleAsync()).PlannedInventoryJson);
    }

    // ---------- AT2-H1-2 hold ----------
    [Fact]
    public async Task OpenIssueHoldsTheConversionWithoutFlippingSellMode()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        await Assert.ThrowsAsync<ChannexStagingException>(() => Service(db, channex).SyncContentAsync(default));
        channex.Writes.Clear();
        db.ChangeTracker.Clear();

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => Service(db, channex).SyncContentAsync(default));
        Assert.Contains("eksik kişi seçenekleri yeniden gönderilmedi", error.Message);
        var write = Assert.Single(channex.Writes, w => w.Path == $"rate_plans/{PlanId}");
        Assert.Equal("per_person", write.Body["rate_plan"]!["sell_mode"]!.GetValue<string>());
        Assert.Null(write.Body["rate_plan"]!["options"]);
        Assert.Equal("per_person", channex.Plans[PlanId].SellMode);
        Assert.Equal(1, await db.ChannelSyncIssues.CountAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue));
    }

    // ---------- AT2-H1-3 retry ----------
    [Fact]
    public async Task ResolvingTheIssueRetriesAndSucceedsWhenChannexKeepsTheOptions()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        await Assert.ThrowsAsync<ChannexStagingException>(() => Service(db, channex).SyncContentAsync(default));
        var issue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        channex.Mode = ChannexMode.KeepAll;

        var result = await Service(db, channex).SyncContentAsync(default);

        Assert.Empty(result.Notes);
        var plan = channex.Plans[PlanId];
        Assert.Equal("per_person", plan.SellMode);
        Assert.Equal(new[] { 1, 2, 3, 4 }, plan.Options.Select(o => o.Occupancy).OrderBy(o => o).ToArray());
        Assert.Equal(new[] { 2 }, plan.Options.Where(o => o.Primary).Select(o => o.Occupancy).ToArray());
        Assert.False(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue && !i.IsResolved));
    }

    // ---------- AT2-H1-4 price guard for incomplete per_person plan ----------
    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    public async Task IncompleteOccupancyPlanWithholdsAllPrices(int extraGuestPrice)
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        await Assert.ThrowsAsync<ChannexStagingException>(() => Service(db, channex).SyncContentAsync(default));
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = extraGuestPrice;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db, channex);

        await service.PlanAsync(await service.ConnectionAsync(default), true, default);

        var jobs = await db.ChannelSyncOutbox.ToListAsync();
        Assert.Contains(jobs, j => j.Operation == ChannelSyncOperation.Availability);
        // Fiyat gönderilmez; tam gönderim yalnız konaklama kısıtlarını (varsayılanlar dahil) taşır.
        Assert.DoesNotContain(jobs, CarriesPrice);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "rate_structure" && !i.IsResolved));
    }

    // ---------- AT2-H1-5 rollback refused ----------
    [Fact]
    public async Task IncompletePlanKeepsPricesWithheldAndOpensIssue()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly) { RejectPerRoom = true };
        await using var db = await DatabaseAsync();
        var service = Service(db, channex);

        var error = await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));

        Assert.Contains("Sell mode değiştirilemez; plan per_person olarak bırakıldı", error.Message);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue));
        AssertShape(channex.Plans[PlanId], "per_person", 2);

        db.ChangeTracker.Clear();
        service = Service(db, channex);
        await service.PlanAsync(await service.ConnectionAsync(default), true, default);
        Assert.DoesNotContain(await db.ChannelSyncOutbox.ToListAsync(), CarriesPrice);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "rate_structure" && i.ExternalReference == PlanId && !i.IsResolved));
    }

    [Fact]
    public async Task RefusedOccupancyConversionClosesRemoteAvailabilityAndRetryKeepsItClosed()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);

        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        await service.PlanAsync(await service.ConnectionAsync(default), true, default);
        Assert.DoesNotContain(await db.ChannelSyncOutbox.ToListAsync(), CarriesPrice);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(await service.ConnectionAsync(default), default);

        var first = Assert.Single(channex.AriWrites.Where(w => w.Path == "availability"));
        Assert.All(first.Values, value => Assert.Equal(0, value["availability"]!.GetValue<int>()));
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "rate_structure" && !i.IsResolved));

        channex.AriWrites.Clear();
        await service.PlanAsync(await service.ConnectionAsync(default), true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(await service.ConnectionAsync(default), default);
        Assert.All(channex.AriWrites.Where(w => w.Path == "availability").SelectMany(w => w.Values),
            value => Assert.Equal(0, value["availability"]!.GetValue<int>()));
    }

    [Fact]
    public async Task PendingPositiveAvailabilityCannotOverrideOccupancySafetyClosure()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        var service = Service(db, channex);
        var connection = await service.ConnectionAsync(default);
        var today = Microsoft.Extensions.Options.Options.Create(new ChannexOptions()).Value.Today;
        var oldBatch = new ChannexAriBatch("availability", [new Dictionary<string, object>
        {
            ["property_id"] = PropertyId, ["room_type_id"] = RoomTypeId,
            ["date_from"] = today.ToString("yyyy-MM-dd"), ["date_to"] = today.ToString("yyyy-MM-dd"), ["availability"] = 2L
        }]);
        var oldJob = new ChannelSyncOutbox { ChannelConnectionId = connection.Id, Operation = ChannelSyncOperation.Availability,
            IdempotencyKey = "old-positive", PayloadJson = JsonSerializer.Serialize(oldBatch), AvailableAt = DateTime.UtcNow.AddHours(1) };
        db.ChannelSyncOutbox.Add(oldJob);
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db, "old-positive");
        await service.SendPendingAsync(connection, default);

        Assert.DoesNotContain(channex.AriWrites, w => w.Path == "availability" &&
            w.Values.Any(value => value["availability"]!.GetValue<int>() > 0));
        Assert.Contains(channex.AriWrites, w => w.Path == "availability" &&
            w.Values.All(value => value["availability"]!.GetValue<int>() == 0));
    }

    [Fact]
    public async Task FailedClosureRetriesTheSameZeroAvailabilityJob()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly) { AvailabilityFailuresRemaining = 3 };
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);

        await service.SendPendingAsync(connection, default);
        var failed = Assert.Single(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability).ToListAsync());
        Assert.Equal(ChannelSyncStatus.Failed, failed.Status);
        var jobId = failed.Id;
        failed.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();

        await service.SendPendingAsync(connection, default);
        var completed = Assert.Single(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability).ToListAsync());
        Assert.Equal(jobId, completed.Id);
        Assert.Equal(ChannelSyncStatus.Completed, completed.Status);
        Assert.All(channex.AriWrites.Where(w => w.Path == "availability").SelectMany(w => w.Values),
            value => Assert.Equal(0, value["availability"]!.GetValue<int>()));
    }

    [Fact]
    public async Task CorrectedPlanDoesNotReopenStockBeforePricesAndReadback()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && i.ExternalReference == RoomTypeId && !i.IsResolved));

        var conversionIssue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        conversionIssue.IsResolved = true;
        conversionIssue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        channex.Mode = ChannexMode.KeepAll;
        await service.SyncContentAsync(default);
        channex.AriWrites.Clear();
        await service.PlanAsync(connection, true, default);

        Assert.DoesNotContain(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability && j.Status != ChannelSyncStatus.Completed).ToListAsync(),
            j => JsonNode.Parse(j.PayloadJson!)!["Values"]!.AsArray().Any(value => value!["availability"]!.GetValue<int>() > 0));
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
    }

    [Fact]
    public async Task MatchingStaleScalarRateCannotReleaseAnIncompatibleOccupancyPlan()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly) { StaleScalarRateReadback = true };
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "rate_structure" && !i.IsResolved));

        Assert.False(await service.TryReleaseSaleHoldsAsync(connection, default));
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        Assert.DoesNotContain(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability && j.Status != ChannelSyncStatus.Completed).ToListAsync(),
            j => JsonNode.Parse(j.PayloadJson!)!["Values"]!.AsArray().Any(value => value!["availability"]!.GetValue<int>() > 0));
    }

    [Fact]
    public async Task PartialPriceReadbackKeepsSaleClosedUntilFullReadbackReleasesIt()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);

        var conversionIssue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        conversionIssue.IsResolved = true;
        conversionIssue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        channex.Mode = ChannexMode.KeepAll;
        await service.SyncContentAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);

        channex.PartialPriceReadback = true;
        Assert.False(await service.TryReleaseSaleHoldsAsync(connection, default));
        var failedReadback = await db.ChannexSyncStates.SingleAsync();
        Assert.Equal("failed", failedReadback.LastReadbackStatus);
        Assert.Contains("Satış koruması", failedReadback.LastReadbackError);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        Assert.DoesNotContain(channex.AriWrites.Where(w => w.Path == "availability").SelectMany(w => w.Values),
            value => value["availability"]!.GetValue<int>() > 0);

        (await db.ChannexSyncStates.SingleAsync()).LastReadbackAt = DateTime.UtcNow.AddMinutes(-16);
        await db.SaveChangesAsync();
        channex.PartialPriceReadback = false;
        Assert.True(await service.TryReleaseSaleHoldsAsync(connection, default));
        Assert.False(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        Assert.Contains(channex.AriWrites.Where(w => w.Path == "availability").SelectMany(w => w.Values),
            value => value["availability"]!.GetValue<int>() > 0);
    }

    // Gerçek Channex okuması: per_person planda tek skaler, planın ana kişi fiyatı. Ana kişi fiyatı eşleşince satış koruması
    // kalkar ve geri okuma full_primary olur; skaler ana olmayan kişinin fiyatıysa koruma kalmaz ve doğrulama başarısızdır.
    [Fact]
    public async Task PrimaryScalarReadbackReleasesSaleHoldButNonPrimaryScalarDoesNot()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        var conversionIssue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        conversionIssue.IsResolved = true;
        conversionIssue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        channex.Mode = ChannexMode.KeepAll;
        await service.SyncContentAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);

        // Ana olmayan kişi fiyatı (4 kişi = 9.500) skaler olarak okunur: herhangi bir kişi fiyatıyla eşleşse de kabul edilmez.
        channex.PartialPriceReadback = true;
        Assert.False(await service.TryReleaseSaleHoldsAsync(connection, default));
        Assert.Equal("failed", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));

        (await db.ChannexSyncStates.SingleAsync()).LastReadbackAt = DateTime.UtcNow.AddMinutes(-16);
        await db.SaveChangesAsync();
        channex.PartialPriceReadback = false;
        channex.PrimaryScalarReadback = true;
        Assert.True(await service.TryReleaseSaleHoldsAsync(connection, default));
        Assert.False(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        Assert.Contains(channex.AriWrites.Where(w => w.Path == "availability").SelectMany(w => w.Values),
            value => value["availability"]!.GetValue<int>() > 0);

        var verdict = await service.VerifyDetailedAsync(connection, default);
        Assert.Equal(ChannexReadbackStatus.FullPrimary, verdict.Status);
        Assert.Contains("yalnız ana kişi sayısının fiyatını gösteriyor", verdict.Summary);
        Assert.Equal("full_primary", (await db.ChannexSyncStates.SingleAsync()).LastReadbackStatus);
        Assert.Null(await service.VerifyAsync(connection, default));
    }

    [Fact]
    public async Task ReleasePlanningFailureLeavesTheSaleHoldOpen()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        var failure = new RejectSaleHoldReleaseSave();
        await using var db = await DatabaseAsync(failure);
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        var conversionIssue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        conversionIssue.IsResolved = true;
        conversionIssue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        channex.Mode = ChannexMode.KeepAll;
        await service.SyncContentAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);

        failure.Enabled = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.TryReleaseSaleHoldsAsync(connection, default));
        db.ChangeTracker.Clear();
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        Assert.DoesNotContain(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability && j.Status != ChannelSyncStatus.Completed).ToListAsync(),
            j => JsonNode.Parse(j.PayloadJson!)!["Values"]!.AsArray().Any(value => value!["availability"]!.GetValue<int>() > 0));
    }

    [Fact]
    public async Task PriceChangeDuringReadbackCannotReopenStockWithStalePrices()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        await using var db = await DatabaseAsync();
        foreach (var room in await db.Rooms.ToListAsync()) room.ExtraGuestPrice = 500;
        await db.SaveChangesAsync();
        var service = Service(db, channex);
        await Assert.ThrowsAsync<ChannexStagingException>(() => service.SyncContentAsync(default));
        var connection = await service.ConnectionAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);
        var conversionIssue = await db.ChannelSyncIssues.SingleAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue);
        conversionIssue.IsResolved = true;
        conversionIssue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        channex.Mode = ChannexMode.KeepAll;
        await service.SyncContentAsync(default);
        await service.PlanAsync(connection, true, default);
        await MakeJobsDueAsync(db);
        await service.SendPendingAsync(connection, default);

        channex.AfterRateReadback = () =>
        {
            foreach (var room in db.Rooms) room.BasePrice = 9000;
            db.SaveChanges();
        };
        Assert.False(await service.TryReleaseSaleHoldsAsync(connection, default));
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == "sale_hold" && !i.IsResolved));
        Assert.DoesNotContain(await db.ChannelSyncOutbox.Where(j => j.Operation == ChannelSyncOperation.Availability && j.Status != ChannelSyncStatus.Completed).ToListAsync(),
            j => JsonNode.Parse(j.PayloadJson!)!["Values"]!.AsArray().Any(value => value!["availability"]!.GetValue<int>() > 0));
    }

    // ---------- AT2-H1-6 repair ----------
    [Fact]
    public async Task RepairRecreatesThePlanAndFallsBackWhenOptionsAreRefused()
    {
        var channex = new FakeChannex(ChannexMode.KeepPrimaryOnly);
        channex.Plans.Clear(); // the plan was deleted remotely
        await using var db = await DatabaseAsync();
        var type = await db.ChannelRoomTypes.SingleAsync();

        var result = await Service(db, channex).RepairContentAsync(type.ChannelPropertyMappingId, type.Id, default);

        Assert.True(result.Changed);
        Assert.NotNull(result.OccupancyPricingNote);
        Assert.Contains("plan per_person olarak bırakıldı", result.OccupancyPricingNote);
        var created = Assert.Single(channex.Writes, w => w.Method == "POST" && w.Path == "rate_plans");
        Assert.Equal("per_person", created.Body["rate_plan"]!["sell_mode"]!.GetValue<string>());
        var plan = channex.Plans[result.RatePlanId];
        AssertShape(plan, "per_person", 2);
        Assert.True(await db.ChannelSyncIssues.AnyAsync(i => i.IssueType == ChannexSyncService.ObpConversionIssue && i.ExternalReference == result.RatePlanId && !i.IsResolved));
        Assert.NotEmpty(await db.ChannelSyncOutbox.Where(j => j.Status == ChannelSyncStatus.Pending).ToListAsync()); // full plan queued
    }

    // ---------- helpers ----------
    private static void AssertShape(Plan plan, string sellMode, params int[] occupancies)
    {
        Assert.Equal(sellMode, plan.SellMode);
        Assert.Equal(occupancies, plan.Options.Select(o => o.Occupancy).OrderBy(o => o).ToArray());
    }

    private static int[] Occupancies(JsonNode body) =>
        body["rate_plan"]!["options"]!.AsArray().Select(o => o!["occupancy"]!.GetValue<int>()).OrderBy(o => o).ToArray();

    private static ChannexSyncService Service(ApplicationDbContext db, FakeChannex channex) =>
        new(db, new ChannexStagingClient(new HttpClient(channex)), Microsoft.Extensions.Options.Options.Create(
            new ChannexOptions { PropertyId = PropertyId, ApiKey = "test-key", HorizonDays = 3 }));

    // Fiyat taşıyan ARI işi (rate/rates alanı). Konaklama kısıtı satırları fiyat değildir.
    private static bool CarriesPrice(ChannelSyncOutbox job) => job.Operation == ChannelSyncOperation.RatesAndRestrictions
        && JsonNode.Parse(job.PayloadJson!)!["Values"]!.AsArray().Any(v => v!["rate"] != null || v["rates"] != null);

    private static async Task MakeJobsDueAsync(ApplicationDbContext db, string? exceptKey = null)
    {
        foreach (var job in await db.ChannelSyncOutbox.Where(j => j.Status != ChannelSyncStatus.Completed && j.IdempotencyKey != exceptKey).ToListAsync())
            job.AvailableAt = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
    }

    private static async Task<ApplicationDbContext> DatabaseAsync(RejectSaleHoldReleaseSave? failure = null)
    {
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        if (failure != null) builder.AddInterceptors(failure);
        var options = builder.Options;
        var db = new ApplicationDbContext(options, SingleTenantCompatibility.CreateContext());
        db.Rooms.AddRange(
            new Room { Id = 1, Name = "Room 101", RoomCode = "101", Capacity = 4, BaseGuestCount = 2, BasePrice = 8500 },
            new Room { Id = 2, Name = "Room 102", RoomCode = "102", Capacity = 4, BaseGuestCount = 2, BasePrice = 8500 });
        db.ChannelConnections.Add(new ChannelConnection { Id = 1, ProviderCode = ChannexStagingMappingService.ProviderCode, DisplayName = "Test",
            ApiBaseUrl = ChannexStagingClient.BaseUrl, Properties = [new ChannelPropertyMapping { ExternalPropertyId = PropertyId, PropertyName = "Test",
                RoomTypes = [new ChannelRoomType { Code = "101", Title = Title, ExternalRoomTypeId = RoomTypeId, ExternalRatePlanId = PlanId,
                    RatePlanDisplayName = PlanTitle, IsActive = true,
                    Members = [new ChannelRoomTypeMember { RoomId = 1, IsActive = true }, new ChannelRoomTypeMember { RoomId = 2, IsActive = true }] }] }] });
        await db.SaveChangesAsync();
        return db;
    }

    private sealed class RejectSaleHoldReleaseSave : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            if (Enabled && eventData.Context!.ChangeTracker.Entries<ChannelSyncIssue>()
                .Any(entry => entry.State == EntityState.Modified && entry.Entity.IssueType == "sale_hold" && entry.Entity.IsResolved))
                throw new InvalidOperationException("Simulated release save failure");
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            SavingChanges(eventData, result);
            return ValueTask.FromResult(result);
        }
    }

    private enum ChannexMode { KeepAll, KeepPrimaryOnly }

    private sealed record Option(int Occupancy, bool Primary, string Id);
    private sealed class Plan
    {
        public string SellMode = "per_person";
        public string Title = PlanTitle;
        public string RoomTypeId = FakeChannexDefaults.RoomType;
        public List<Option> Options = [new(2, true, "opt-2")];
    }
    private static class FakeChannexDefaults { public const string RoomType = RoomTypeId; }

    // Minimal stateful Channex: one property, one room type and its rate plans. KeepPrimaryOnly reproduces the staging
    // behaviour: a per_person write keeps only the primary occupancy option (in the write response and on read-back).
    private sealed class FakeChannex(ChannexMode mode) : HttpMessageHandler
    {
        public ChannexMode Mode { get; set; } = mode;
        public bool RejectPerRoom { get; init; }
        public Dictionary<string, Plan> Plans { get; } = new() { [PlanId] = new Plan() };
        public List<(string Method, string Path, JsonNode Body)> Writes { get; } = new();
        public List<(string Path, List<JsonNode> Values)> AriWrites { get; } = new();
        public int AvailabilityFailuresRemaining { get; set; }
        public bool PartialPriceReadback { get; set; }
        public bool PrimaryScalarReadback { get; set; }
        public bool StaleScalarRateReadback { get; set; }
        public Action? AfterRateReadback { get; set; }
        private readonly Dictionary<string, int> remoteStock = new();
        private readonly Dictionary<string, JsonNode> remoteRates = new();
        private string roomTitle = Title;
        private int roomCount = 2, adults = 4, created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.Replace("/api/v1/", "");
            if (request.Method == HttpMethod.Get)
            {
                if (path == "restrictions" && AfterRateReadback is { } afterRateReadback)
                {
                    AfterRateReadback = null;
                    afterRateReadback();
                }
                return path switch
                {
                    "properties/options" => Json(new { data = new[] { new { id = PropertyId, attributes = new { title = "Test", currency = "TRY" } } } }),
                    "room_types" => Json(new { data = new[] { new { id = RoomTypeId,
                        attributes = new { title = roomTitle, count_of_rooms = roomCount, occ_adults = adults, room_kind = "room" },
                        relationships = new { property = new { data = new { id = PropertyId } } } } }, meta = new { total = 1 } }),
                    "rate_plans" => Json(new { data = Plans.Select(p => PlanJson(p.Key, p.Value)).ToArray(), meta = new { total = Plans.Count } }),
                    "availability" => Json(new { data = new Dictionary<string, object> { [RoomTypeId] = remoteStock } }),
                    "restrictions" => Json(new { data = new Dictionary<string, object> { [PlanId] = StaleScalarRateReadback
                        ? remoteStock.Keys.ToDictionary(date => date, _ => (object)new { rate = 8500m,
                            min_stay_arrival = 1, closed_to_arrival = false, closed_to_departure = false })
                        : remoteRates.ToDictionary(p => p.Key, p => RestrictionReadback(p.Value)) } }),
                    _ => throw new InvalidOperationException("Unexpected GET " + path)
                };
            }
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            if (path is "availability" or "restrictions")
            {
                var values = body["values"]!.AsArray().Select(value => value!.DeepClone()).ToList();
                AriWrites.Add((path, values));
                if (path == "availability" && AvailabilityFailuresRemaining-- > 0)
                    return Json(new { errors = new { code = "unavailable" } }, HttpStatusCode.ServiceUnavailable);
                foreach (var value in values)
                {
                    var first = DateOnly.Parse(value["date_from"]!.GetValue<string>());
                    var last = DateOnly.Parse(value["date_to"]!.GetValue<string>());
                    for (var date = first; date <= last; date = date.AddDays(1))
                    {
                        var key = date.ToString("yyyy-MM-dd");
                        if (path == "availability") remoteStock[key] = value["availability"]!.GetValue<int>();
                        else
                        {
                            // Channex kısmi günceller: satırdaki alanlar o günün kaydına işlenir (tam gönderim konaklama
                            // kısıtlarını fiyattan ayrı satırlarda, varsayılanlar dahil gönderir).
                            if (!remoteRates.TryGetValue(key, out var stored)) remoteRates[key] = stored = new JsonObject();
                            foreach (var (name, field) in value.AsObject())
                                if (name == "rates")
                                    stored["rates"] = JsonSerializer.SerializeToNode(field!.AsArray().Select(rate => new
                                    {
                                        occupancy = rate!["occupancy"]!.GetValue<int>(), rate = rate["rate"]!.GetValue<decimal>() / 100m
                                    }).ToArray());
                                else if (name is not ("property_id" or "rate_plan_id" or "date_from" or "date_to"))
                                    stored[name] = field!.DeepClone();
                        }
                    }
                }
                return Json(new { data = new { } });
            }
            Writes.Add((request.Method.Method, path, body));
            if (path == $"properties/{PropertyId}") return Json(new { data = new { id = PropertyId } });
            if (path == $"room_types/{RoomTypeId}")
            {
                var room = body["room_type"]!;
                roomTitle = room["title"]!.GetValue<string>(); roomCount = room["count_of_rooms"]!.GetValue<int>(); adults = room["occ_adults"]!.GetValue<int>();
                return Json(new { data = new { id = RoomTypeId } });
            }
            if (request.Method == HttpMethod.Post && path == "rate_plans")
            {
                var id = $"99999999-9999-4999-8999-{++created:D12}";
                var plan = new Plan { Options = [] };
                Apply(plan, body["rate_plan"]!);
                Plans[id] = plan;
                return Json(new { data = PlanJson(id, plan) }, HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Put && path.StartsWith("rate_plans/", StringComparison.Ordinal))
            {
                var id = path["rate_plans/".Length..];
                var attributes = body["rate_plan"]!;
                if (RejectPerRoom && attributes["sell_mode"]?.GetValue<string>() == "per_room"
                    || attributes["sell_mode"]?.GetValue<string>() != Plans[id].SellMode)
                    return Json(new { errors = new { code = "validation_error", title = "Validation Error", details = new { sell_mode = new[] { "cannot be changed" } } } },
                        HttpStatusCode.UnprocessableEntity);
                Apply(Plans[id], attributes);
                return Json(new { data = PlanJson(id, Plans[id]) });
            }
            throw new InvalidOperationException($"Unexpected {request.Method} {path}");
        }

        private object RestrictionReadback(JsonNode stored)
        {
            var value = stored.DeepClone().AsObject();
            // Gerçek Channex per_person planı tek skaler `rate` ile okur. PrimaryScalarReadback: planın ana seçeneğinin fiyatı;
            // PartialPriceReadback: ana olmayan (en büyük) kişi sayısının fiyatı.
            if ((PartialPriceReadback || PrimaryScalarReadback) && stored["rates"] is JsonArray rates)
            {
                var primary = Plans[PlanId].Options.Single(o => o.Primary).Occupancy;
                var pick = rates.Where(r => PrimaryScalarReadback
                        ? r!["occupancy"]!.GetValue<int>() == primary : r!["occupancy"]!.GetValue<int>() != primary)
                    .OrderByDescending(r => r!["occupancy"]!.GetValue<int>()).First()!;
                value.Remove("rates");
                value["rate"] = pick["rate"]!.GetValue<decimal>();
            }
            value["min_stay_arrival"] = 1;
            value["closed_to_arrival"] = false;
            value["closed_to_departure"] = false;
            return value;
        }

        private void Apply(Plan plan, JsonNode attributes)
        {
            plan.SellMode = attributes["sell_mode"]!.GetValue<string>();
            plan.Title = attributes["title"]!.GetValue<string>();
            plan.RoomTypeId = attributes["room_type_id"]!.GetValue<string>();
            if (attributes["options"] is not JsonArray options) return;
            var sent = options.Select(o => new Option(o!["occupancy"]!.GetValue<int>(), o["is_primary"]!.GetValue<bool>(),
                o["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString())).ToList();
            plan.Options = plan.SellMode == "per_person" && Mode == ChannexMode.KeepPrimaryOnly ? sent.Where(o => o.Primary).ToList() : sent;
        }

        private static object PlanJson(string id, Plan plan) => new
        {
            id,
            attributes = new { title = plan.Title, currency = "TRY", sell_mode = plan.SellMode, rate_mode = "manual",
                options = plan.Options.Select(o => new { id = o.Id, occupancy = o.Occupancy, is_primary = o.Primary, rate = "0.00" }).ToArray() },
            relationships = new { property = new { data = new { id = PropertyId } }, room_type = new { data = new { id = plan.RoomTypeId } } }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(value)) };
    }
}
