namespace IVA.HotelManagement.Core.DTOs;

public class RoomAmenityDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string IconClass { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public List<RoomAmenityTranslationDto> Translations { get; set; } = new();
}

public class RoomAmenityTranslationDto
{
    public string LanguageCode { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public class RoomAmenityCreateDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string IconClass { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public List<RoomAmenityTranslationDto> Translations { get; set; } = new();
}