namespace IVA.HotelManagement.Core.Entities;

public class AgencyUser : BaseEntity
{
    public int AgencyId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;

    [System.Text.Json.Serialization.JsonIgnore]
    public string? PasswordHash { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public int AccessFailedCount { get; set; }
    public DateTime? LockoutEndUtc { get; set; }

    public Agency Agency { get; set; } = null!;
}
