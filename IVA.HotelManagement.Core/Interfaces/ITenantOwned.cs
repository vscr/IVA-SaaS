namespace IVA.HotelManagement.Core.Interfaces;

public interface ITenantOwned
{
    Guid TenantId { get; set; }
}
