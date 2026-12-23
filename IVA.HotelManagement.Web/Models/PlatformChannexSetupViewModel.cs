using IVA.HotelManagement.Web.Services;

namespace IVA.HotelManagement.Web.Models;

public sealed class PlatformChannexSetupViewModel
{
    public ChannexOperationsViewModel Operations { get; set; } = new();
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public required ChannexActivationStatus Status { get; set; }
    public required ChannexConnectionSnapshot Connection { get; set; }
    public string? SourcePanelUrl { get; set; }
    public string? MappingPanelUrl { get; set; }
}
