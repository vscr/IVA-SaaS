namespace IVA.HotelManagement.Core.DTOs;

public class RoomImageDto
{
    public int Id { get; set; }
    public int RoomId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string? AltText { get; set; }
    public int DisplayOrder { get; set; }
    public bool IsCover { get; set; }
    public long FileSize { get; set; }
    public string FileSizeText => FileSize switch
    {
        < 1024 => $"{FileSize} B",
        < 1024 * 1024 => $"{FileSize / 1024.0:F1} KB",
        _ => $"{FileSize / (1024.0 * 1024.0):F1} MB"
    };
    public bool IsVideo { get; set; }
}