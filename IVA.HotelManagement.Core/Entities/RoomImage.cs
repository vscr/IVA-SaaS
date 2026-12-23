using System.ComponentModel.DataAnnotations;

namespace IVA.HotelManagement.Core.Entities;

public class RoomImage : BaseEntity
{
    public int RoomId { get; set; }
    public Room Room { get; set; } = null!;

    [Required]
    [MaxLength(500)]
    public string FileName { get; set; } = string.Empty;  // "room101_1.jpg"

    [Required]
    [MaxLength(500)]
    public string FilePath { get; set; } = string.Empty;   // "/uploads/rooms/room101_1.jpg"

    [MaxLength(200)]
    public string? AltText { get; set; }  // SEO için alt text

    public int DisplayOrder { get; set; }  // Sıralama (0, 1, 2...)

    public bool IsCover { get; set; }  // Kapak fotoğrafı mı?

    public long FileSize { get; set; }  // Byte cinsinden
    public bool IsVideo { get; set; } = false;  // Video mu fotoğraf mı?
}