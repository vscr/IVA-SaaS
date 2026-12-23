namespace IVA.HotelManagement.Core.Entities;

/// <summary>Havuzdaki bir Feature'ın dil bazlı adı — bir kez tanımlanır, tüm odalara yansır.</summary>
public class FeatureTranslation : IVA.HotelManagement.Core.Interfaces.ITenantOwned
{
    public Guid TenantId { get; set; }
    public int Id { get; set; }
    public int FeatureId { get; set; }
    public string LanguageCode { get; set; } = string.Empty; // "tr", "en", "ar"
    public string Name { get; set; } = string.Empty;

    // Navigation
    public Feature Feature { get; set; } = null!;
}