using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

public sealed class RoomFormOptions
{
    public string? Version { get; set; } = "";
    public bool EditExtras { get; set; }
    public List<RoomFeatureChoice> Features { get; set; } = [];
    public List<RoomExtraChoice> Extras { get; set; } = [];
}
public sealed class RoomFeatureChoice
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public FeatureKind Kind { get; set; }
    public bool IsActive { get; set; }
    public bool Selected { get; set; }
    public int Quantity { get; set; } = 1;
}
public sealed class RoomExtraChoice
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public ExtraServicePricingType PricingType { get; set; }
    public bool IsActive { get; set; }
    public bool Selected { get; set; }
    public string? Price { get; set; } = "0.00";
}
