using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IVA.HotelManagement.Tests;

public sealed partial class ChannexEnvironmentTests
{
    [TenantDataIsolationTests.LocalSqlFact]
    public Task ChangingOnlyCalendarHorizonInvalidatesItsExistingPlan() => WithPostgresAsync(async (provider, _, _) =>
    {
        await SeedAsync(provider);
        DateTime original;
        await using (var seed = await TenantScopeAsync(provider))
        {
            var db = seed.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            original = DateTime.UtcNow;
            db.ChannexSyncStates.Add(new ChannexSyncState { ChannelConnectionId = (await db.ChannelConnections.SingleAsync()).Id,
                LastFullPushAt = original });
            await db.SaveChangesAsync();
        }
        var model = Model(ChannexEnvironment.Staging, "", false);
        var unchanged = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, model);
        Assert.Null(unchanged.Error);
        await using (var check = await TenantScopeAsync(provider))
            Assert.NotNull((await check.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannexSyncStates.SingleAsync()).LastFullPushAt);
        model.HorizonDays = 500;
        model.PropertyId = Guid.Parse(PropertyId).ToString("B"); // Equivalent GUID notation must still find the same connection.
        var changed = await provider.GetRequiredService<ChannexActivationService>().SaveConnectionAsync(TenantId, model);
        Assert.Null(changed.Error);
        await using var restart = await TenantScopeAsync(provider);
        Assert.Null((await restart.ServiceProvider.GetRequiredService<ApplicationDbContext>().ChannexSyncStates.SingleAsync()).LastFullPushAt);
        Assert.Equal(500, restart.ServiceProvider.GetRequiredService<TenantIntegrationStore>().Read<ChannexOptions>("Channex")!.HorizonDays);
    });
}
