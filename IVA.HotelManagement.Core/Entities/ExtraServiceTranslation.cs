namespace IVA.HotelManagement.Core.Entities;

public class ExtraServiceTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }

    public int ExtraServiceId { get; set; }
    public ExtraService ExtraService { get; set; } = null!;

    public string LanguageCode { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}