namespace IVA.HotelManagement.Core.Models;

/// <summary>Tenant-owned secrets; endpoints come exclusively from the platform bank catalog.</summary>
public sealed class NestPaySettings
{
    public string Bank { get; set; } = "";
    public string Environment { get; set; } = "sandbox";
    public string StoreNo { get; set; } = "";
    public string StoreKey { get; set; } = "";
    public string ApiUser { get; set; } = "";
    public string ApiPassword { get; set; } = "";
    public bool IsEnabled { get; set; }
}
