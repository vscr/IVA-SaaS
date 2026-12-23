using System.Security.Claims;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformOnboardingTests
{
    private static PlatformAuthorization Auth(params string[] owners)
        => new(Options.Create(new PlatformOptions { Owners = owners.ToList() }));

    private static ClaimsPrincipal User(bool authenticated, params (string type, string value)[] claims)
    {
        var identity = authenticated
            ? new ClaimsIdentity(claims.Select(c => new Claim(c.type, c.value)), "TestAuth")
            : new ClaimsIdentity();
        return new ClaimsPrincipal(identity);
    }

    private static ApplicationDbContext Db() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public void OwnerMatchesByEmailNameOrIdAndRejectsOthers()
    {
        var auth = Auth("owner@iva.com", "user-99");
        Assert.True(auth.IsOwner(User(true, (ClaimTypes.Email, "owner@iva.com"), ("amr", "mfa"))));
        Assert.True(auth.IsOwner(User(true, (ClaimTypes.Name, "OWNER@IVA.COM"), ("amr", "mfa"))));
        Assert.True(auth.IsOwner(User(true, (ClaimTypes.NameIdentifier, "user-99"), ("amr", "mfa"))));
        Assert.False(auth.IsOwner(User(true, (ClaimTypes.Email, "owner@iva.com"))));
        Assert.True(auth.IsConfiguredOwner(User(true, (ClaimTypes.Email, "owner@iva.com"))));
        Assert.False(auth.IsOwner(User(true, (ClaimTypes.Email, "hotel-admin@iva.com"))));
        Assert.False(auth.IsOwner(User(false, (ClaimTypes.Email, "owner@iva.com"))));   // anonymous
        Assert.False(Auth().IsOwner(User(true, (ClaimTypes.Email, "owner@iva.com"))));   // no owners configured
    }

    [Fact]
    public async Task DomainResolvesOnlyAfterActivationAndVerification()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("otel-a", "Otel A");
        Assert.False(tenant.IsActive); // draft until activated

        // Activation also requires an active Owner; seed one so this test covers the domain gate.
        db.Users.Add(new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = "o@a.com",
            NormalizedUserName = "O@A.COM", Email = "o@a.com", NormalizedEmail = "O@A.COM", FullName = "O" });
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(tenant.Id, "o@a.com", TenantRole.Owner);

        var domain = await catalog.AddDomainAsync(tenant.Id, "otel-a.example.com");
        Assert.Null(await catalog.ResolveHostAsync("otel-a.example.com")); // unverified + inactive

        // Activation now requires a verified address, so it is refused until the domain is verified.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetActiveAsync(tenant.Id, true));

        await catalog.VerifyDomainAsync(tenant.Id, domain.Id);
        Assert.Null(await catalog.ResolveHostAsync("otel-a.example.com")); // verified but still inactive

        await catalog.SetActiveAsync(tenant.Id, true);
        var resolved = await catalog.ResolveHostAsync("otel-a.example.com");
        Assert.NotNull(resolved);
        Assert.Equal(tenant.Id, resolved!.Id);
        Assert.Equal("Europe/Istanbul", resolved.TimeZoneId);
    }

    [Fact]
    public async Task SetTimeZoneValidatesAndUpdates()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("otel-b", "Otel B");

        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetTimeZoneAsync(tenant.Id, "Totally/Invalid"));
        await catalog.SetTimeZoneAsync(tenant.Id, "Europe/London");
        Assert.Equal("Europe/London", (await db.Tenants.SingleAsync(t => t.Id == tenant.Id)).TimeZoneId);
    }

    [Fact]
    public void PlatformHostMatchingIsCaseInsensitiveAndOptOut()
    {
        var opts = new PlatformOptions { Hosts = { "admin.localhost", "panel.iva.com" } };
        Assert.True(opts.IsPlatformHost("ADMIN.localhost"));
        Assert.True(opts.IsPlatformHost("panel.iva.com"));
        Assert.False(opts.IsPlatformHost("hotel-a.localhost"));
        Assert.False(opts.IsPlatformHost(null));
        Assert.False(new PlatformOptions().IsPlatformHost("admin.localhost")); // no hosts configured => off
    }

    [Fact]
    public async Task AddMembershipLinksExistingUserAndUpdatesRole()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("otel-c", "Otel C");
        // Populate the normalized columns as ASP.NET Identity (UserManager) does — AddMembership matches
        // on NormalizedEmail/NormalizedUserName so lookups are case-insensitive (incl. on PostgreSQL).
        db.Users.Add(new ApplicationUser
        {
            UserName = "admin@otel-c.com", NormalizedUserName = "ADMIN@OTEL-C.COM",
            Email = "admin@otel-c.com", NormalizedEmail = "ADMIN@OTEL-C.COM", FullName = "Admin"
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddMembershipAsync(tenant.Id, "yok@yok.com", TenantRole.Owner));

        // Different casing must still resolve the same user.
        await catalog.AddMembershipAsync(tenant.Id, "Admin@Otel-C.com", TenantRole.Staff);
        var membership = await db.TenantMemberships.SingleAsync();
        Assert.Equal(TenantRole.Staff, membership.Role);
        Assert.True(membership.IsActive);

        // Re-adding updates the existing membership rather than duplicating it.
        await catalog.AddMembershipAsync(tenant.Id, "admin@otel-c.com", TenantRole.Owner);
        Assert.Equal(1, await db.TenantMemberships.CountAsync());
        Assert.Equal(TenantRole.Owner, (await db.TenantMemberships.SingleAsync()).Role);
    }
}
