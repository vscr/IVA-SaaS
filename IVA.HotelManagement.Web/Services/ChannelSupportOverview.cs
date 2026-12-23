using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Models;

namespace IVA.HotelManagement.Web.Services;

public sealed class ChannelSupportOverview(IServiceScopeFactory scopes)
{
    public async Task<ChannexOperationsViewModel> ReadAsync(Guid id, CancellationToken ct, string? actor = null, bool overviewOnly = false)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantAccessService>().InitializePlatformAsync(id, ct);
        return await ActivatorUtilities.CreateInstance<ChannexScreenReader>(scope.ServiceProvider).ReadAsync(
            new Dictionary<string, object?>(), actor, ct, overviewOnly);
    }
    public async Task<HashSet<Guid>> ProblemsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var result = new HashSet<Guid>();
        foreach (var id in ids)
        {
            var model = await ReadAsync(id, ct, overviewOnly: true);
            if (model.Outage != null || model.FeedStale || model.FailedJobCount > 0 || model.ConnectionProblem || model.SupportRequestedRecently)
                result.Add(id);
        }
        return result;
    }
}
