using IVA.HotelManagement.Core.Enums;

namespace IVA.HotelManagement.Core.DTOs;

/// <summary>Havuzdaki (katalog) bir öğe — admin liste/form için.</summary>
public class FeatureCatalogDto
{
    public int Id { get; set; }
    public string IconClass { get; set; } = string.Empty;
    public FeatureKind Kind { get; set; }
    public bool IsActive { get; set; } = true;
    public string NameTr { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public string NameAr { get; set; } = string.Empty;
    public int UsageCount { get; set; } // kaç odada atanmış (silmeden önce uyarı için)
}

/// <summary>Bir odaya atanmış bağ (RoomFeature) — atama ekranı için.</summary>
public class RoomFeatureAssignmentDto
{
    public int RoomFeatureId { get; set; }  // bağ satırı Id
    public int FeatureId { get; set; }
    public string IconClass { get; set; } = string.Empty;
    public FeatureKind Kind { get; set; }
    public string Name { get; set; } = string.Empty; // aktif/TR dile göre
    public int Quantity { get; set; }
    public int SortOrder { get; set; }
}