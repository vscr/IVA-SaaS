namespace IVA.HotelManagement.Core.Interfaces;

public interface IPermissionService
{
    Task<bool> HasPermissionAsync(string roleName, string permissionKey);
    Task<List<Core.Entities.Permission>> GetAllPermissionsAsync();
    Task<List<Core.Entities.RolePermission>> GetRolePermissionsAsync(string roleName);
    Task SetPermissionAsync(string roleName, string permissionKey, bool isGranted);
    Task ResetRolePermissionsToDefaultsAsync(string roleName);
    Task SeedPermissionsAsync();
}
