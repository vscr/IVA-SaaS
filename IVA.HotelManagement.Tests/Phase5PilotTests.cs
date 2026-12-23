using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class Phase5PilotTests
{
    private sealed record FixedTenant(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "hotel", "Hotel");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Fact]
    public void HostingGateNeedsBothFlags()
    {
        MultiTenantHostingGate.Ensure(false, false);                 // single-tenant: fine
        MultiTenantHostingGate.Ensure(false, true);                  // pilot flag alone: fine (no hosting)
        MultiTenantHostingGate.Ensure(true, true);                   // deliberate pilot: fine
        Assert.Throws<InvalidOperationException>(() => MultiTenantHostingGate.Ensure(true, false)); // stray flag refused
    }

    [Fact]
    public async Task TwoHotelsOnboardResolveByHostAndStayIsolated()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

        // Onboard two hotels through the platform catalog (create -> domain -> verify -> activate).
        await using var catalogDb = new ApplicationDbContext(options);
        var catalog = new TenantCatalogService(catalogDb);
        var a = await Onboard(catalogDb, catalog, "hotel-a", "Hotel A", "hotel-a.localhost", "owner-a@x.com");
        var b = await Onboard(catalogDb, catalog, "hotel-b", "Hotel B", "hotel-b.localhost", "owner-b@x.com");

        // Host resolution returns the right hotel; unknown host resolves to nothing.
        var resolvedA = await catalog.ResolveHostAsync("hotel-a.localhost");
        var resolvedB = await catalog.ResolveHostAsync("hotel-b.localhost");
        Assert.Equal(a, resolvedA!.Id);
        Assert.Equal(b, resolvedB!.Id);
        Assert.Null(await catalog.ResolveHostAsync("unknown.localhost"));

        // Each hotel writes its own room in its own tenant scope.
        await using (var dbA = new ApplicationDbContext(options, new FixedTenant(a)))
        {
            dbA.Rooms.Add(new Room { Name = "A-101", RoomCode = "101", IsActive = true });
            await dbA.SaveChangesAsync();
        }
        await using (var dbB = new ApplicationDbContext(options, new FixedTenant(b)))
        {
            dbB.Rooms.Add(new Room { Name = "B-101", RoomCode = "101", IsActive = true });
            await dbB.SaveChangesAsync();
        }

        // Isolation: each scope sees only its own room, even with the same room code.
        await using var readA = new ApplicationDbContext(options, new FixedTenant(a));
        await using var readB = new ApplicationDbContext(options, new FixedTenant(b));
        Assert.Equal("A-101", (await readA.Rooms.SingleAsync()).Name);
        Assert.Equal("B-101", (await readB.Rooms.SingleAsync()).Name);
    }

    private static async Task<Guid> Onboard(ApplicationDbContext db, TenantCatalogService catalog, string slug, string name, string host, string ownerEmail)
    {
        var tenant = await catalog.CreateAsync(slug, name);
        db.Users.Add(new ApplicationUser { Id = Guid.NewGuid().ToString(), UserName = ownerEmail,
            NormalizedUserName = ownerEmail.ToUpperInvariant(), Email = ownerEmail, NormalizedEmail = ownerEmail.ToUpperInvariant(), FullName = "Owner" });
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(tenant.Id, ownerEmail, TenantRole.Owner);
        var domain = await catalog.AddDomainAsync(tenant.Id, host);
        await catalog.VerifyDomainAsync(tenant.Id, domain.Id);
        await catalog.SetActiveAsync(tenant.Id, true); // activation now requires a verified address + active Owner
        return tenant.Id;
    }
}
