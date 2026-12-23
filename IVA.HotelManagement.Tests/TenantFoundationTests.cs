using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantFoundationTests
{
    [Theory]
    [InlineData(" HOTEL.Example.COM. ", "hotel.example.com")]
    [InlineData("bücher.example", "xn--bcher-kva.example")]
    public void HostsHaveOneCanonicalRepresentation(string input, string expected)
        => Assert.Equal(expected, TenantNames.NormalizeHost(input));

    [Theory]
    [InlineData("https://hotel.example")]
    [InlineData("hotel.example:443")]
    [InlineData("*.example.com")]
    [InlineData("hotel.example/path")]
    [InlineData("127.0.0.1")]
    [InlineData("hotel..example")]
    public void NonHostInputIsRejected(string input)
        => Assert.Throws<ArgumentException>(() => TenantNames.NormalizeHost(input));

    [Fact]
    public void UnresolvedScopeHasNoDefaultHotel()
    {
        var context = new TenantContext();
        Assert.False(context.IsResolved);
        Assert.Throws<InvalidOperationException>(() => context.Tenant);
        Assert.Throws<InvalidOperationException>(() => new TenantResourceNames(context).CacheKey("calendar"));
    }

    [Fact]
    public async Task DraftAndUnverifiedHostsNeverResolve()
    {
        await using var db = Database();
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("Hotel-A", "Hotel A");
        var domain = await catalog.AddDomainAsync(tenant.Id, "A.Example.com");
        Assert.Equal("hotel-a", tenant.Slug);
        Assert.Null(await catalog.ResolveHostAsync(domain.Host));
        tenant.IsActive = true;
        await db.SaveChangesAsync();
        Assert.Null(await catalog.ResolveHostAsync(domain.Host));
        domain.VerifiedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        Assert.Equal(tenant.Id, (await catalog.ResolveHostAsync("a.example.com."))!.Id);
        Assert.Null(await catalog.ResolveHostAsync("a.example.com.attacker.test"));
        tenant.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Null(await catalog.ResolveHostAsync(domain.Host));
    }

    [Fact]
    public async Task DuplicateSlugAndHostCannotBeAssignedToAnotherHotel()
    {
        await using var db = Database();
        var catalog = new TenantCatalogService(db);
        var first = await catalog.CreateAsync("hotel-a", "Hotel A");
        var second = await catalog.CreateAsync("hotel-b", "Hotel B");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.CreateAsync("HOTEL-A", "Duplicate"));
        await catalog.AddDomainAsync(first.Id, "a.example.com");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddDomainAsync(second.Id, "A.EXAMPLE.COM."));
    }

    [Fact]
    public async Task UserCannotEnterAnotherHotelOrUseRevokedMembership()
    {
        await using var db = Database();
        var (first, second) = await SeedAsync(db);
        var context = new TenantContext();
        var access = Access(db, context);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => access.InitializeUserAsync("b.example.com", "user-a"));
        Assert.False(context.IsResolved);
        await access.InitializeUserAsync("a.example.com", "user-a");
        Assert.Equal(first.Id, context.Tenant.Id);
        Assert.Equal(TenantRole.Administrator, context.Role);
        Assert.Equal("user-a", context.UserId);
        var membership = await db.TenantMemberships.SingleAsync();
        membership.IsActive = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Access(db, new TenantContext()).InitializeUserAsync("a.example.com", "user-a"));
    }

    [Fact]
    public async Task PublicContextCannotBeReboundOrUpgradedInSameScope()
    {
        await using var db = Database();
        var (first, second) = await SeedAsync(db);
        var context = new TenantContext();
        var access = Access(db, context);
        await access.InitializePublicAsync("a.example.com");
        Assert.Null(context.Role);
        Assert.Null(context.UserId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.InitializeJobAsync(second.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => access.InitializeUserAsync("a.example.com", "user-a"));
        Assert.Equal(first.Id, context.Tenant.Id);
    }

    [Fact]
    public async Task IndependentJobsAndResourcesArePartitionedByTenant()
    {
        await using var db = Database();
        var (first, second) = await SeedAsync(db);
        var firstContext = new TenantContext();
        var secondContext = new TenantContext();
        await Access(db, firstContext).InitializeJobAsync(first.Id);
        await Access(db, secondContext).InitializeJobAsync(second.Id);
        var firstResources = new TenantResourceNames(firstContext);
        var secondResources = new TenantResourceNames(secondContext);
        Assert.NotEqual(firstResources.CacheKey("calendar:1"), secondResources.CacheKey("calendar:1"));
        Assert.NotEqual(firstResources.StorageKey("rooms", "photo.jpg"), secondResources.StorageKey("rooms", "photo.jpg"));
        Assert.Throws<ArgumentException>(() => firstResources.StorageKey("..", "secret"));
        Assert.Throws<ArgumentException>(() => firstResources.StorageKey("rooms/../../secret"));
        Assert.Throws<ArgumentException>(() => firstResources.StorageKey("C:\\secret"));
    }

    [Fact]
    public async Task UnknownAndSuspendedJobsDoNotGetAContext()
    {
        await using var db = Database();
        var (first, _) = await SeedAsync(db);
        var context = new TenantContext();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Access(db, context).InitializeJobAsync(Guid.NewGuid()));
        first.IsActive = false;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Access(db, context).InitializeJobAsync(first.Id));
        Assert.False(context.IsResolved);
    }

    [Fact]
    public void SqlModelEnforcesCatalogUniquenessAndRestrictsDeletion()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=ModelOnly;Username=postgres;Password=postgres").Options);
        var domain = db.Model.FindEntityType(typeof(TenantDomain))!;
        Assert.Contains(domain.GetIndexes(), i => i.IsUnique && i.Properties.Single().Name == "Host");
        var membership = db.Model.FindEntityType(typeof(TenantMembership))!;
        Assert.Equal(new[] { "TenantId", "UserId" }, membership.FindPrimaryKey()!.Properties.Select(p => p.Name));
        Assert.All(membership.GetForeignKeys(), fk => Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior));
    }

    private static TenantAccessService Access(ApplicationDbContext db, TenantContext context)
        => new(db, new TenantCatalogService(db), context);

    private static ApplicationDbContext Database() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(Tenant First, Tenant Second)> SeedAsync(ApplicationDbContext db)
    {
        var first = new Tenant { Name = "Hotel A", Slug = "hotel-a", IsActive = true,
            Domains = [new TenantDomain { Host = "a.example.com", VerifiedAt = DateTime.UtcNow }] };
        var second = new Tenant { Name = "Hotel B", Slug = "hotel-b", IsActive = true,
            Domains = [new TenantDomain { Host = "b.example.com", VerifiedAt = DateTime.UtcNow }] };
        db.Tenants.AddRange(first, second);
        db.Users.Add(new ApplicationUser { Id = "user-a", UserName = "user-a" });
        db.TenantMemberships.Add(new TenantMembership { TenantId = first.Id, UserId = "user-a", Role = TenantRole.Administrator });
        await db.SaveChangesAsync();
        return (first, second);
    }
}
