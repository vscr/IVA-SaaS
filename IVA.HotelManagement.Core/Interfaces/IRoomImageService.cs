using IVA.HotelManagement.Core.DTOs;

namespace IVA.HotelManagement.Core.Interfaces;

public interface IRoomImageService
{
    Task<List<RoomImageDto>> GetImagesByRoomIdAsync(int roomId);
    /// <summary>Uploaded counts the saved files; Error names the skipped ones (also on partial success).</summary>
    Task<(bool Success, string? Error, int Uploaded)> UploadImagesAsync(int roomId, List<ImageUploadItem> files);
    Task<(bool Success, string? Error)> DeleteImageAsync(int imageId);
    Task<(bool Success, string? Error)> SetCoverAsync(int imageId);
    Task<(bool Success, string? Error)> ReorderImagesAsync(int roomId, List<int> imageIds);
    Task<(bool Success, string? Error)> UpdateAltTextAsync(int imageId, string? altText);
}

public class ImageUploadItem
{
    public Stream Stream { get; set; } = null!;
    public string FileName { get; set; } = string.Empty;
    public long FileSize { get; set; }
}