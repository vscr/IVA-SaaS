using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

public class ExtraService : BaseEntity
{

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    public ExtraServicePricingType PricingType { get; set; }

    public bool IsActive { get; set; } = true;
    public int SortOrder { get; set; }

    public string? IconClass { get; set; }

    public ICollection<RoomExtraService> RoomExtraServices { get; set; } = new List<RoomExtraService>();

    public ICollection<ExtraServiceTranslation> Translations { get; set; } = new List<ExtraServiceTranslation>();
}