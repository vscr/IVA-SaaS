using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace IVA.HotelManagement.Tests;

public class IntegrationConfigurationTests
{
    private sealed record TenantContext(Guid Id) : ITenantContext
    {
        public bool IsResolved => true;
        public TenantIdentity Tenant => new(Id, "test", "Test");
        public TenantRole? Role => null;
        public string? UserId => null;
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("")]
    [InlineData("missing-key")]
    public async Task UnreadableSavedCredentialsDisableSyncInsteadOfUsingFallback(string failure)
    {
        var tenant = new TenantContext(Guid.NewGuid());
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options, tenant);
        var keyring = new EphemeralDataProtectionProvider();
        var store = new TenantIntegrationStore(db, keyring);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Tenancy:EnableMultiTenantHosting"] = "true",
            [$"TenantIntegrations:{tenant.Id:D}:Channex:Enabled"] = "true",
            [$"TenantIntegrations:{tenant.Id:D}:Channex:ApiKey"] = "fallback-key"
        }).Build();
        Assert.Equal("fallback-key", store.ResolveChannexOptions(config, tenant).ApiKey);
        await store.SaveAsync("Channex", new ChannexOptions { Enabled = true, ApiKey = "saved-key" });
        Assert.Equal("saved-key", store.ResolveChannexOptions(config, tenant).ApiKey);
        if (failure == "missing-key") store = new TenantIntegrationStore(db, new EphemeralDataProtectionProvider());
        else
        {
            (await db.TenantIntegrationCredentials.SingleAsync()).ProtectedPayload = failure;
            await db.SaveChangesAsync();
        }
        Assert.Throws<IntegrationCredentialException>(() => store.Read<ChannexOptions>("Channex"));
        var blocked = store.ResolveChannexOptions(config, tenant);
        Assert.False(blocked.Enabled);
        Assert.Empty(blocked.ApiKey);
        Assert.Empty(blocked.PropertyId);
        // Recovery overwrites the unreadable record, without needing to decrypt it first.
        await store.SaveAsync("Channex", new ChannexOptions { ApiKey = "replacement", Enabled = false });
        Assert.Equal("replacement", store.ResolveChannexOptions(config, tenant).ApiKey);
        Assert.False(store.ResolveChannexOptions(config, tenant).Enabled);
    }
}
