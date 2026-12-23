using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Controllers;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class PlatformAdminTests
{
    [Fact]
    public async Task HotelListPanelLinkKeepsSchemeTenantHostAndDevelopmentPort()
    {
        await using var db = Db();
        var tenant = new Tenant
        {
            Id = Guid.NewGuid(), Slug = "hotel-a", Name = "Hotel A", IsActive = true,
            Domains = [new TenantDomain { Host = "hotel-a.localhost", IsPrimary = true, VerifiedAt = DateTime.UtcNow }]
        };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        var controller = new PlatformController(new TenantCatalogService(db), null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Scheme = "http";
        controller.Request.Host = new HostString("admin.localhost", 5187);

        var result = Assert.IsType<ViewResult>(await controller.Index(null, null, null, default));
        var row = Assert.Single(Assert.IsType<PlatformListViewModel>(result.Model).Rows);

        Assert.True(row.CanOpen);
        Assert.Equal("http://hotel-a.localhost:5187/", row.SiteUrl);
        Assert.Equal("http://hotel-a.localhost:5187/Admin/Dashboard", row.PanelUrl);
    }

    [Fact]
    public void ChannexConfigurationVisibilityUsesPersistedGrantNotSubmittedCheckboxes()
    {
        var persistedOn = new PlatformDetailViewModel
        {
            AllowedModulesJson = "[\"channel_channex\"]",
            SelectedModulesInput = []
        };
        var submittedOnly = new PlatformDetailViewModel
        {
            AllowedModulesJson = "[]",
            SelectedModulesInput = [ModuleKeys.ChannelChannex]
        };

        Assert.True(persistedOn.ChannexModuleGranted);
        Assert.False(submittedOnly.ChannexModuleGranted);
    }

    [Fact]
    public void PlatformSurfaceIsReadOnlyGetsAndAntiforgeryPostsWithNoGenericMembershipForm()
    {
        var c = typeof(PlatformController);
        Assert.NotNull(Attribute.GetCustomAttribute(c, typeof(PlatformOwnerAttribute))); // owners only
        foreach (var name in new[] { nameof(PlatformController.Index), nameof(PlatformController.Detail), nameof(PlatformController.New) })
        {
            var m = c.GetMethod(name)!;
            Assert.NotNull(Attribute.GetCustomAttribute(m, typeof(HttpGetAttribute)));
            Assert.Null(Attribute.GetCustomAttribute(m, typeof(HttpPostAttribute)));
        }
        foreach (var name in new[]
        {
            nameof(PlatformController.Create), nameof(PlatformController.SaveGeneral), nameof(PlatformController.ChangeAddress),
            nameof(PlatformController.VerifyDomain), nameof(PlatformController.ChangeOwner), nameof(PlatformController.SetModules),
            nameof(PlatformController.SetActive)
        })
        {
            var m = c.GetMethod(name)!;
            Assert.NotNull(Attribute.GetCustomAttribute(m, typeof(HttpPostAttribute)));
            Assert.NotNull(Attribute.GetCustomAttribute(m, typeof(ValidateAntiForgeryTokenAttribute)));
        }
        // Generic user/role management was removed from the platform surface (owner change is separate).
        Assert.Null(c.GetMethod("AddMembership"));
        Assert.Null(c.GetMethod("SetMembershipActive"));
    }

    private static ApplicationDbContext Db() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static ApplicationUser AddUser(ApplicationDbContext db, string email, string? passwordHash = null)
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(), UserName = email, NormalizedUserName = email.ToUpperInvariant(),
            Email = email, NormalizedEmail = email.ToUpperInvariant(), FullName = email, PasswordHash = passwordHash
        };
        db.Users.Add(user);
        return user;
    }

    // ---- Platform login redirect safety (pure) ----
    // isLocalUrl mirrors Url.IsLocalUrl: only same-site absolute paths are local.
    private static bool IsLocal(string u) => u.StartsWith('/') && !u.StartsWith("//") && !u.StartsWith("/\\");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example.com/steal")]      // external
    [InlineData("//evil.example.com")]                   // protocol-relative external
    [InlineData("/\\evil.example.com")]                  // backslash trick
    [InlineData("/")]                                     // Home — must not redirect here
    [InlineData("/Admin/Dashboard")]                      // tenant route — not a platform route
    [InlineData("/Account/Login?ReturnUrl=%2FPlatform")] // login page — would loop
    [InlineData("/Platform/Login?ReturnUrl=%2FPlatform")] // the login page now lives under /Platform
    [InlineData("/platform/twofactor")]
    [InlineData("/Platform/Logout/")]
    [InlineData("/PlatformX/secret")]                     // not a /Platform boundary match
    [InlineData("/Platform/../Home/Index")]               // dot-segment traversal
    [InlineData("/Platform/./x")]                          // single-dot segment
    [InlineData("/Platform/%2e%2e/Home")]                 // encoded ".."
    [InlineData("/Platform%2f..%2fHome")]                 // encoded "/" + ".."
    [InlineData("/Platform\\..\\Home")]                   // backslash traversal
    public void PlatformLoginFallsBackToPlatformForNonPlatformReturnUrl(string? returnUrl)
        => Assert.Equal("/Platform", PlatformLoginFlow.SafeReturnUrl(returnUrl, IsLocal));

    [Theory]
    [InlineData("/Platform", "/Platform")]
    [InlineData("/Platform/abc", "/Platform/abc")]
    [InlineData("/Platform?q=1", "/Platform?q=1")]
    public void PlatformLoginHonorsPlatformManagementReturnUrl(string returnUrl, string expected)
        => Assert.Equal(expected, PlatformLoginFlow.SafeReturnUrl(returnUrl, IsLocal));

    // ---- One domain per tenant ----
    [Fact]
    public async Task SecondDomainIsRejected()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        await catalog.AddDomainAsync(t.Id, "a.example.com");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddDomainAsync(t.Id, "b.example.com"));
        Assert.Single(await db.TenantDomains.Where(d => d.TenantId == t.Id).ToListAsync());
    }

    [Fact]
    public async Task ChangeAddressReplacesAtomicallyAndResetsVerification()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        AddUser(db, "owner@a.com"); await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "owner@a.com", TenantRole.Owner);
        var d1 = await catalog.AddDomainAsync(t.Id, "old.example.com");
        await catalog.VerifyDomainAsync(t.Id, d1.Id);
        await catalog.SetActiveAsync(t.Id, true);
        Assert.NotNull(await catalog.ResolveHostAsync("old.example.com"));

        await catalog.ChangeAddressAsync(t.Id, "new.example.com");
        Assert.Null(await catalog.ResolveHostAsync("old.example.com"));     // old host no longer resolves
        Assert.Null(await catalog.ResolveHostAsync("new.example.com"));     // new host unverified => not served
        var only = Assert.Single(await db.TenantDomains.Where(d => d.TenantId == t.Id).ToListAsync());
        Assert.Equal("new.example.com", only.Host);
        Assert.Null(only.VerifiedAt);
    }

    [Fact]
    public async Task DomainCannotBeStolenByAnotherTenant()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var a = await catalog.CreateAsync("otel-a", "Otel A");
        var b = await catalog.CreateAsync("otel-b", "Otel B");
        await catalog.AddDomainAsync(a.Id, "shared.example.com");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeAddressAsync(b.Id, "shared.example.com"));
    }

    [Fact]
    public async Task ActivationRequiresVerifiedAddress()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        AddUser(db, "owner@a.com"); await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "owner@a.com", TenantRole.Owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetActiveAsync(t.Id, true)); // no domain
        var d = await catalog.AddDomainAsync(t.Id, "a.example.com");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetActiveAsync(t.Id, true)); // unverified
        await catalog.VerifyDomainAsync(t.Id, d.Id);
        await catalog.SetActiveAsync(t.Id, true);
        Assert.True((await db.Tenants.SingleAsync(x => x.Id == t.Id)).IsActive);
    }

    [Fact]
    public async Task ActivationRequiresActiveOwner()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        var d = await catalog.AddDomainAsync(t.Id, "a.example.com");
        await catalog.VerifyDomainAsync(t.Id, d.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetActiveAsync(t.Id, true)); // verified but no owner
        AddUser(db, "owner@a.com"); await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "owner@a.com", TenantRole.Owner);
        await catalog.SetActiveAsync(t.Id, true);
        Assert.True((await db.Tenants.SingleAsync(x => x.Id == t.Id)).IsActive);
    }

    [Fact]
    public async Task OwnerRoleCannotBeDowngradedOnActiveTenant()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        AddUser(db, "owner@a.com"); await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "owner@a.com", TenantRole.Owner);
        var d = await catalog.AddDomainAsync(t.Id, "a.example.com");
        await catalog.VerifyDomainAsync(t.Id, d.Id);
        await catalog.SetActiveAsync(t.Id, true);
        // Changing the sole Owner's role away from Owner would orphan the active tenant.
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddMembershipAsync(t.Id, "owner@a.com", TenantRole.Staff));
        Assert.Equal(TenantRole.Owner, (await db.TenantMemberships.SingleAsync(m => m.TenantId == t.Id)).Role);
    }

    [Fact]
    public async Task DomainVerificationRequiresMatchingTenant()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var a = await catalog.CreateAsync("otel-a", "Otel A");
        var b = await catalog.CreateAsync("otel-b", "Otel B");
        var da = await catalog.AddDomainAsync(a.Id, "a.example.com");
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.VerifyDomainAsync(b.Id, da.Id)); // wrong tenant id
        Assert.Null((await db.TenantDomains.SingleAsync(x => x.Id == da.Id)).VerifiedAt);
        await catalog.VerifyDomainAsync(a.Id, da.Id);
        Assert.NotNull((await db.TenantDomains.SingleAsync(x => x.Id == da.Id)).VerifiedAt);
    }

    // ---- One owner per tenant ----
    [Fact]
    public async Task SecondOwnerIsRejectedButSameUserIsIdempotent()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        AddUser(db, "one@otel.com"); AddUser(db, "two@otel.com");
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "one@otel.com", TenantRole.Owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.AddMembershipAsync(t.Id, "two@otel.com", TenantRole.Owner));
        await catalog.AddMembershipAsync(t.Id, "one@otel.com", TenantRole.Owner); // same user again: ok
        Assert.Equal(1, await db.TenantMemberships.CountAsync(m => m.TenantId == t.Id && m.Role == TenantRole.Owner));
    }

    [Fact]
    public async Task ChangeOwnerTransfersAtomicallyWithoutTouchingOtherTenantsOrPassword()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var a = await catalog.CreateAsync("otel-a", "Otel A");
        var b = await catalog.CreateAsync("otel-b", "Otel B");
        var u1 = AddUser(db, "one@otel.com", passwordHash: "HASH-1");
        var u2 = AddUser(db, "two@otel.com", passwordHash: "HASH-2");
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(a.Id, "one@otel.com", TenantRole.Owner);
        await catalog.AddMembershipAsync(b.Id, "one@otel.com", TenantRole.Owner); // u1 also owns tenant B

        await catalog.ChangeOwnerAsync(a.Id, "two@otel.com");

        var owners = await db.TenantMemberships.Where(m => m.TenantId == a.Id && m.Role == TenantRole.Owner).ToListAsync();
        Assert.Equal(u2.Id, Assert.Single(owners).UserId);                       // u2 is the new owner
        Assert.False(await db.TenantMemberships.AnyAsync(m => m.TenantId == a.Id && m.UserId == u1.Id)); // u1 access ended here
        Assert.True(await db.TenantMemberships.AnyAsync(m => m.TenantId == b.Id && m.UserId == u1.Id && m.Role == TenantRole.Owner)); // B untouched
        Assert.Equal("HASH-1", (await db.Users.SingleAsync(x => x.Id == u1.Id)).PasswordHash); // no password reset
        Assert.Equal("HASH-2", (await db.Users.SingleAsync(x => x.Id == u2.Id)).PasswordHash);
    }

    [Fact]
    public async Task ChangeOwnerToUnknownUserFailsAndKeepsExistingOwner()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        var u1 = AddUser(db, "one@otel.com");
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "one@otel.com", TenantRole.Owner);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.ChangeOwnerAsync(t.Id, "ghost@nowhere.com"));
        var owner = Assert.Single(await db.TenantMemberships.Where(m => m.TenantId == t.Id && m.Role == TenantRole.Owner).ToListAsync());
        Assert.Equal(u1.Id, owner.UserId); // unchanged
    }

    [Fact]
    public async Task ActiveTenantCannotBeLeftWithoutOwner()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        var u1 = AddUser(db, "one@otel.com");
        await db.SaveChangesAsync();
        await catalog.AddMembershipAsync(t.Id, "one@otel.com", TenantRole.Owner);
        var d = await catalog.AddDomainAsync(t.Id, "a.example.com");
        await catalog.VerifyDomainAsync(t.Id, d.Id);
        await catalog.SetActiveAsync(t.Id, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetMembershipActiveAsync(t.Id, u1.Id, false));
    }

    [Fact]
    public async Task InvalidTimeZoneRejectedAndValidPreserved()
    {
        await using var db = Db();
        var catalog = new TenantCatalogService(db);
        var t = await catalog.CreateAsync("otel-a", "Otel A");
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.UpdateGeneralAsync(t.Id, "Otel A", "Totally/Invalid"));
        await catalog.UpdateGeneralAsync(t.Id, "Otel A Yeni", "Europe/London");
        var saved = await db.Tenants.SingleAsync(x => x.Id == t.Id);
        Assert.Equal("Otel A Yeni", saved.Name);
        Assert.Equal("Europe/London", saved.TimeZoneId);
    }
}
