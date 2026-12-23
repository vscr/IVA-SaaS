using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

internal static class ChildPolicyLoader
{
    public static async Task<ChildPolicy> LoadAsync(ApplicationDbContext context) =>
        ChildPolicy.FromSettings(await context.SiteSettings.AsNoTracking()
            .Where(s => s.Key == ChildPolicy.BandsKey || s.Key == ChildPolicy.LegacyFreeAgeKey
                        || s.Key == ChildPolicy.LegacyMaxAgeKey)
            .ToDictionaryAsync(s => s.Key, s => s.Value));
}
