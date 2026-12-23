using IVA.HotelManagement.Web.Services;

namespace IVA.HotelManagement.Tests;

internal static class ChannexActivationTestExtensions
{
    // Test shorthand for the two product steps: the platform grants the module, the hotel picks Channex.
    public static async Task<ChannexActivationStatus> EnableAsync(this ChannexActivationService channex, Guid tenantId,
        CancellationToken ct = default)
    {
        await channex.GrantAsync(tenantId, ct);
        return await channex.RefreshAsync(tenantId, ct);
    }
}
