namespace IVA.HotelManagement.Core.Entities;

public class Permission
{
    public int Id { get; set; }
    public string Key { get; set; } = string.Empty;        // "reservations.view"
    public string DisplayName { get; set; } = string.Empty; // "Rezervasyonları Görüntüle"
    public string Group { get; set; } = string.Empty;       // "Rezervasyonlar"
    public int SortOrder { get; set; } = 0;
}