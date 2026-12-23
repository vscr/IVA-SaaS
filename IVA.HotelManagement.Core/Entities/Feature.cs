using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.Entities;

/// <summary>
/// Ortak özellik/olanak havuzu (katalog). Tanım (ikon + 3 dilli isim) bir kez
/// yapılır, odalara RoomFeature bağ tablosu üzerinden atanır.
/// </summary>
public class Feature : BaseEntity
{
    public string IconClass { get; set; } = string.Empty; // "bi bi-wifi"
    public FeatureKind Kind { get; set; } = FeatureKind.Amenity;
    public bool IsActive { get; set; } = true;

    // Navigation
    public ICollection<FeatureTranslation> Translations { get; set; } = new List<FeatureTranslation>();
    public ICollection<RoomFeature> RoomFeatures { get; set; } = new List<RoomFeature>();
}