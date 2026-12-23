using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class RoomTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    public int LanguageId { get; set; }
    public Language Language { get; set; } = null!;

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(4000)]
    public string? Description { get; set; }

    [MaxLength(200)] public string? BedLayout { get; set; }
    [MaxLength(200)] public string? ViewDescription { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
