using IVA.HotelManagement.Core.Interfaces;
using Microsoft.Extensions.Configuration;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

public static class TenantIntegrationOptions
{
    // Deployment-owned secrets; tenant administrators never choose this configuration path.
    // Missing tenant settings must not inherit the existing hotel's credentials.
    public static T Read<T>(IConfiguration configuration, ITenantContext tenant, string section) where T : class, new()
    {
        var id = tenant.Tenant.Id;
        var legacy = !configuration.GetValue("Tenancy:EnableMultiTenantHosting", false)
            && id == SingleTenantCompatibility.TenantId;
        var path = legacy ? section : $"TenantIntegrations:{id:D}:{section}";
        return configuration.GetSection(path).Get<T>() ?? new T();
    }
}
