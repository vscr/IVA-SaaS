namespace IVA.HotelManagement.Core.Interfaces;

public interface IFileUploadService
{
    Task<(string FileName, string FilePath, long FileSize)> UploadImageAsync(
        Stream fileStream, string originalFileName, string subFolder);
    bool DeleteImage(string filePath);
    bool IsValidImage(string fileName, long fileSize);
    bool IsValidVideo(string fileName, long fileSize);
}