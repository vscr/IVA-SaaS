using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class SiteSetting : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    [Key]
    [MaxLength(100)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Value { get; set; }

    [MaxLength(200)]
    public string? Description { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}