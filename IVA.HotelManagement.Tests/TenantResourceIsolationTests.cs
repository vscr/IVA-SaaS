using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantResourceIsolationTests
{
    private static ITenantContext Tenant(Guid? id = null) => new TestTenant(id ?? Guid.NewGuid());

    private sealed record TestTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Fact]
    public void SharedCacheRequiresTenantAndSurvivesScopeDisposal()
    {
        using var shared = new MemoryCache(new MemoryCacheOptions());
        var a = Tenant();
        var b = Tenant();
        var first = new TenantMemoryCache(shared, a);
        var second = new TenantMemoryCache(shared, b);
        shared.Set("key", "legacy-global-value");
        Assert.False(first.TryGetValue("key", out _));
        first.Set("key", "A");
        second.Set("key", "B");
        first.Remove("key");
        Assert.Equal("B", second.Get<string>("key"));
        first.Dispose();
        Assert.Equal("B", new TenantMemoryCache(shared, b).Get<string>("key"));
        var unresolved = new TenantMemoryCache(shared, new TenantContext());
        Assert.Throws<InvalidOperationException>(() => unresolved.Get<string>("key"));
        Assert.Throws<InvalidOperationException>(() => unresolved.Set("key", "unsafe"));
        Assert.Throws<InvalidOperationException>(() => unresolved.Remove("key"));
    }

    [Fact]
    public void InventoryTokenCannotBeReusedBySameUserInAnotherHotel()
    {
        using var shared = new MemoryCache(new MemoryCacheOptions());
        var a = Tenant();
        var first = new ChannexInventoryCache(new TenantMemoryCache(shared, a));
        var second = new ChannexInventoryCache(new TenantMemoryCache(shared, Tenant()));
        var inventory = new ChannexInventory(new ChannexTestProperty("property", "A", "TRY"), [], []);
        var token = first.Store("same-user", inventory);
        Assert.Null(second.Get("same-user", token));
        Assert.Same(inventory, new ChannexInventoryCache(new TenantMemoryCache(shared, a)).Get("same-user", token));
    }

    [Fact]
    public void ReadbackDetailsRequireMatchingTenantUserEnvironmentPropertyAndTimestamp()
    {
        using var shared = new MemoryCache(new MemoryCacheOptions());
        var tenant = Tenant();
        var first = new ChannexReadbackDetailsCache(new TenantMemoryCache(shared, tenant));
        var property = Guid.NewGuid();
        var time = DateTime.UtcNow;
        var details = new ChannexReadbackDetails(time, ChannexEnvironment.Staging, property.ToString("D"), [], 0, 0, 0, 0);
        first.Store("owner", details);
        Assert.Same(details, first.Get("owner", ChannexEnvironment.Staging, property.ToString("B"), new DateTime(time.Ticks / 10 * 10, DateTimeKind.Utc)));
        Assert.Same(details, new ChannexReadbackDetailsCache(new TenantMemoryCache(shared, tenant)).Get("owner", ChannexEnvironment.Staging, property.ToString(), time));
        Assert.Null(new ChannexReadbackDetailsCache(new TenantMemoryCache(shared, Tenant())).Get("owner", ChannexEnvironment.Staging, property.ToString(), time));
        Assert.Null(first.Get("another-user", ChannexEnvironment.Staging, property.ToString(), time));
        Assert.Null(first.Get("owner", ChannexEnvironment.Production, property.ToString(), time));
        Assert.Null(first.Get("owner", ChannexEnvironment.Staging, Guid.NewGuid().ToString(), time));
        Assert.Null(first.Get("owner", ChannexEnvironment.Staging, property.ToString(), time.AddSeconds(1)));
        Assert.Null(first.Get(null, ChannexEnvironment.Staging, property.ToString(), time));
        var next = details with { CheckedAt = time.AddMinutes(1) };
        first.Store("owner", next);
        Assert.Null(first.Get("owner", ChannexEnvironment.Staging, property.ToString(), time));
        Assert.Same(next, first.Get("owner", ChannexEnvironment.Staging, property.ToString(), next.CheckedAt));
    }

    [Fact]
    public async Task CalendarReadsAndBlockedDateInvalidationAreTenantScoped()
    {
        using var shared = new MemoryCache(new MemoryCacheOptions());
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = Tenant();
        var b = Tenant();
        await using var dbA = new ApplicationDbContext(options, a);
        await using var dbB = new ApplicationDbContext(options, b);
        var roomA = new Room { Name = "A", RoomCode = "101", IsActive = true };
        var roomB = new Room { Name = "B", RoomCode = "101", IsActive = true };
        dbA.Rooms.Add(roomA);
        dbB.Rooms.Add(roomB);
        await dbA.SaveChangesAsync();
        await dbB.SaveChangesAsync();
        var cacheA = new TenantMemoryCache(shared, a);
        var cacheB = new TenantMemoryCache(shared, b);
        var calendarA = new CalendarService(dbA, cacheA);
        var calendarB = new CalendarService(dbB, cacheB);
        var overviewA = await calendarA.GetAvailabilityOverviewAsync(2026, 10);
        var overviewB = await calendarB.GetAvailabilityOverviewAsync(2026, 10);
        Assert.NotSame(overviewA, overviewB);
        await calendarA.GetPublicRoomCalendarAsync(roomA.Id, 2026, 10);
        // A's cached room must not bypass B's database filter.
        var foreignRoom = await calendarB.GetPublicRoomCalendarAsync(roomA.Id, 2026, 10);
        Assert.Empty(foreignRoom.RoomName);
        // Sihirbazın oda × gün ızgarası: her otel yalnız kendi odasını görür, önbellek otele göre ayrık.
        var gridA = await calendarA.GetPublicAvailabilityGridAsync(new DateTime(2026, 10, 1), 3);
        Assert.Equal(roomA.Id, Assert.Single(gridA.Rooms).RoomId);
        Assert.Equal(roomB.Id, Assert.Single((await calendarB.GetPublicAvailabilityGridAsync(new DateTime(2026, 10, 1), 3)).Rooms).RoomId);
        Assert.All(gridA.Rooms[0].Nights, n => Assert.Equal(AvailabilityNightStatus.Available, n.Status));
        await new BlockedDateService(dbA, cacheA).AddAsync(roomA.Id, new DateTime(2026, 10, 1), new DateTime(2026, 10, 2));
        Assert.Equal(AvailabilityNightStatus.Closed,
            (await calendarA.GetPublicAvailabilityGridAsync(new DateTime(2026, 10, 1), 3)).Rooms[0].Nights[0].Status);
        Assert.All((await calendarB.GetPublicAvailabilityGridAsync(new DateTime(2026, 10, 1), 3)).Rooms[0].Nights,
            n => Assert.Equal(AvailabilityNightStatus.Available, n.Status));
        Assert.False(cacheA.TryGetValue($"public_room_calendar_{roomA.Id}_2026_10", out _));
        Assert.Contains("2026-10-01", (await calendarA.GetAvailabilityOverviewAsync(2026, 10)).FullyBlockedDates);
        Assert.Same(overviewB, await calendarB.GetAvailabilityOverviewAsync(2026, 10));
        Assert.Empty(overviewB.FullyBlockedDates);
    }

    [Fact]
    public async Task TranslationsAndInvalidationDoNotCrossHotels()
    {
        using var shared = new MemoryCache(new MemoryCacheOptions());
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var a = Tenant();
        var b = Tenant();
        await using var dbA = new ApplicationDbContext(options, a);
        await using var dbB = new ApplicationDbContext(options, b);
        var language = new Language { Code = "tr", Name = "Türkçe" };
        dbA.Languages.Add(language);
        dbA.Translations.Add(new Translation { Language = language, Key = "title", Value = "A" });
        await dbA.SaveChangesAsync();
        dbB.Translations.Add(new Translation { LanguageId = language.Id, Key = "title", Value = "B" });
        await dbB.SaveChangesAsync();
        var first = new TranslationService(dbA, new TenantMemoryCache(shared, a));
        var second = new TranslationService(dbB, new TenantMemoryCache(shared, b));
        Assert.Equal("A", await first.GetTranslationAsync("tr", "title"));
        var cachedB = await second.GetTranslationsForLanguageAsync("tr");
        Assert.Equal("B", cachedB["title"]);
        (await dbA.Translations.SingleAsync()).Value = "A updated";
        await dbA.SaveChangesAsync();
        first.InvalidateCache();
        Assert.Equal("A updated", await first.GetTranslationAsync("tr", "title"));
        Assert.Same(cachedB, await second.GetTranslationsForLanguageAsync("tr"));
    }

    [Fact]
    public async Task MediaUsesTenantFoldersAndRejectsForeignDeletionAndTraversal()
    {
        using var folder = new TestFolder();
        var a = Tenant();
        var first = new FileUploadService(folder.Path, a);
        var second = new FileUploadService(folder.Path, Tenant());
        using var content = new MemoryStream(TestMedia.Jpeg());
        var file = await first.UploadImageAsync(content, "photo.jpg", "rooms/101");
        Assert.StartsWith($"/uploads/tenants/{a.Tenant.Id:N}/rooms/101/", file.FilePath);
        Assert.False(second.DeleteImage(file.FilePath));
        Assert.True(File.Exists(folder.Absolute(file.FilePath)));
        Assert.False(first.DeleteImage($"/uploads/tenants/{a.Tenant.Id:N}/../../../../sentinel.txt"));
        Assert.False(first.DeleteImage($"/uploads/tenants/{a.Tenant.Id:N}/rooms/101/{file.FileName}:stream"));
        Assert.False(first.DeleteImage($"/uploads/tenants/{a.Tenant.Id:N}/%2e%2e/sentinel.txt"));
        foreach (var invalid in new[] { "../other", "/rooms", "rooms\\..\\other", "rooms//101", "rooms." })
            await Assert.ThrowsAsync<ArgumentException>(() => first.UploadImageAsync(content, "photo.jpg", invalid));
        await Assert.ThrowsAsync<ArgumentException>(() => first.UploadImageAsync(content, "payload.html", "rooms"));
        Assert.True(first.DeleteImage(file.FilePath));
        Assert.False(File.Exists(folder.Absolute(file.FilePath)));
    }

    [Fact]
    public async Task LegacyDeletionIsExplicitAndUnresolvedUploadsFail()
    {
        using var folder = new TestFolder();
        Directory.CreateDirectory(folder.Absolute("/uploads/site"));
        var legacy = "/uploads/site/old.jpg";
        await File.WriteAllTextAsync(folder.Absolute(legacy), "old");
        Assert.False(new FileUploadService(folder.Path, Tenant(), true).DeleteImage(legacy));
        Assert.False(new FileUploadService(folder.Path, SingleTenantCompatibility.CreateContext()).DeleteImage(legacy));
        Assert.True(new FileUploadService(folder.Path, SingleTenantCompatibility.CreateContext(), true).DeleteImage(legacy));
        var unresolved = new FileUploadService(folder.Path, new TenantContext());
        await Assert.ThrowsAsync<InvalidOperationException>(() => unresolved.UploadImageAsync(new MemoryStream([1]), "a.jpg", "site"));
        Assert.Throws<InvalidOperationException>(() => unresolved.DeleteImage(legacy));
    }

    [Fact]
    public async Task OversizedUploadIsRemovedEvenWhenStreamLengthIsNotCheckedByCaller()
    {
        using var folder = new TestFolder();
        var service = new FileUploadService(folder.Path, Tenant());
        using var content = new MemoryStream(new byte[10 * 1024 * 1024 + 1]);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UploadImageAsync(content, "huge.jpg", "site"));
        Assert.Empty(Directory.GetFiles(folder.Path, "*", SearchOption.AllDirectories));
    }

    private sealed class TestFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "IVA_TenantMedia_" + Guid.NewGuid().ToString("N"));
        public TestFolder() => Directory.CreateDirectory(Path);
        public string Absolute(string url) => System.IO.Path.Combine(Path, url.TrimStart('/'));
        public void Dispose() => Directory.Delete(Path, true);
    }
}
