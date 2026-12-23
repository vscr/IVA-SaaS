using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

public class ReservationExtraService : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int ReservationId { get; set; }
    public int ExtraServiceId { get; set; }
    public decimal Price { get; set; }
    public ExtraServicePricingType PricingType { get; set; }
    public decimal TotalAmount { get; set; }
    public string ExtraServiceName { get; set; } = string.Empty; // snapshot

    public Reservation Reservation { get; set; } = null!;
    public ExtraService ExtraService { get; set; } = null!;
}