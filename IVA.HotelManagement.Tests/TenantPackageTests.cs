using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed class TenantPackageTests
{
    private sealed record Context(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => TenantRole.Owner;
        public string? UserId => "owner";
    }

    private static DbContextOptions<ApplicationDbContext> Options() =>
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    [Fact]
    public async Task NewTenantHasStandardFeaturesWithoutAnyGrant()
    {
        var options = Options();
        await using var platform = new ApplicationDbContext(options);
        var tenant = await new TenantCatalogService(platform).CreateAsync("fresh", "Fresh");
        await using var db = new ApplicationDbContext(options, new Context(tenant.Id));
        var modules = new ModuleService(new SiteSettingService(db));

        Assert.Equal("[]", tenant.AllowedModulesJson);
        Assert.Equal(TenantPackages.Standard, TenantPackages.Resolve(tenant.PackageName, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson)));
        foreach (var included in TenantPackages.IncludedModules) Assert.True(await modules.IsEnabledAsync(included));
        foreach (var premium in TenantPackages.PremiumModules) Assert.False(await modules.IsEnabledAsync(premium));
    }

    [Fact]
    public async Task PremiumSelectionsApplyAndStandardClearsThem()
    {
        var options = Options();
        await using var platform = new ApplicationDbContext(options);
        var catalog = new TenantCatalogService(platform);
        var tenant = await catalog.CreateAsync("premium", "Premium");
        await using var db = new ApplicationDbContext(options, new Context(tenant.Id));
        var modules = new ModuleService(new SiteSettingService(db));

        await catalog.SetPackageAsync(tenant.Id, "premium", [ModuleKeys.OnlinePayment, ModuleKeys.OnlinePayment]);
        Assert.Equal(TenantPackages.Premium, tenant.PackageName);
        Assert.Equal("[\"online_payment\"]", tenant.AllowedModulesJson);
        Assert.True(await modules.IsEnabledAsync(ModuleKeys.OnlinePayment));
        Assert.False(await modules.IsEnabledAsync(ModuleKeys.PassportOcr));

        // Standart pakette gönderilen Premium seçimleri yok sayılır.
        await catalog.SetPackageAsync(tenant.Id, TenantPackages.Standard, [ModuleKeys.PassportOcr]);
        Assert.Equal(TenantPackages.Standard, tenant.PackageName);
        Assert.Equal("[]", tenant.AllowedModulesJson);
        Assert.False(await modules.IsEnabledAsync(ModuleKeys.OnlinePayment));
        Assert.True(await modules.IsEnabledAsync(ModuleKeys.Agency));
    }

    [Fact]
    public async Task PackageFormRejectsUnknownPackageAndNonPremiumModules()
    {
        await using var db = new ApplicationDbContext(Options());
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("strict", "Strict");
        await catalog.SetPackageAsync(tenant.Id, TenantPackages.Premium, [ModuleKeys.PassportOcr]);

        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetPackageAsync(tenant.Id, "Gold", []));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetPackageAsync(tenant.Id, TenantPackages.Premium, [ModuleKeys.Agency]));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SetPackageAsync(tenant.Id, TenantPackages.Premium, ["e_invoice"]));

        Assert.Equal(TenantPackages.Premium, tenant.PackageName);
        Assert.Equal("[\"passport_ocr\"]", tenant.AllowedModulesJson);
    }

    [Fact]
    public async Task PackageFormNeverGrantsOrRemovesChannex()
    {
        await using var db = new ApplicationDbContext(Options());
        var catalog = new TenantCatalogService(db);
        var tenant = await catalog.CreateAsync("channex", "Channex");

        await catalog.SetPackageAsync(tenant.Id, TenantPackages.Premium, [ModuleKeys.ChannelChannex]);
        Assert.Equal("[]", tenant.AllowedModulesJson);

        tenant.AllowedModulesJson = "[\"channel_channex\"]";
        await db.SaveChangesAsync();
        await catalog.SetPackageAsync(tenant.Id, TenantPackages.Premium, [ModuleKeys.PassportOcr]);
        Assert.Contains(ModuleKeys.ChannelChannex, ModuleKeys.ReadAllowed(tenant.AllowedModulesJson));
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.SetPackageAsync(tenant.Id, TenantPackages.Standard, []));
        Assert.Equal(TenantPackages.Premium, tenant.PackageName);
    }

    [Theory]
    [InlineData(null, "[]", TenantPackages.Standard)]
    [InlineData("Pro", "[\"agency\",\"pdf_confirmation\"]", TenantPackages.Standard)]
    [InlineData("Pro", "[\"online_payment\"]", TenantPackages.Premium)]
    [InlineData(null, "[\"channel_channex\"]", TenantPackages.Premium)]
    [InlineData("premium", "[]", TenantPackages.Premium)]
    public void LegacyPackageNamesResolveFromGrants(string? name, string json, string expected) =>
        Assert.Equal(expected, TenantPackages.Resolve(name, ModuleKeys.ReadAllowed(json)));
}
