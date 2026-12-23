namespace IVA.HotelManagement.Core.Entities;

public class RolePermission : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public string RoleName { get; set; } = string.Empty;    // "Manager"
    public string PermissionKey { get; set; } = string.Empty; // "reservations.view"
    public bool IsGranted { get; set; } = false;
}