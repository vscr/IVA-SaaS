using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Application.Services;

public class RoomImageService : IRoomImageService
{
    private readonly ApplicationDbContext _context;
    private readonly IFileUploadService _fileService;

    public RoomImageService(ApplicationDbContext context, IFileUploadService fileService)
    {
        _context = context;
        _fileService = fileService;
    }

    public async Task<List<RoomImageDto>> GetImagesByRoomIdAsync(int roomId)
    {
        return await _context.RoomImages
            .Where(ri => ri.RoomId == roomId)
            .OrderBy(ri => ri.DisplayOrder)
            .Select(ri => new RoomImageDto
            {
                Id = ri.Id,
                RoomId = ri.RoomId,
                FileName = ri.FileName,
                FilePath = ri.FilePath,
                AltText = ri.AltText,
                DisplayOrder = ri.DisplayOrder,
                IsCover = ri.IsCover,
                FileSize = ri.FileSize,
                IsVideo = ri.IsVideo
            })
            .ToListAsync();
    }

    public async Task<(bool Success, string? Error, int Uploaded)> UploadImagesAsync(int roomId, List<ImageUploadItem> files)
    {
        var room = await _context.Rooms.FindAsync(roomId);
        if (room == null)
            return (false, "Oda bulunamadı.", 0);

        var maxOrder = await _context.RoomImages
            .Where(ri => ri.RoomId == roomId)
            .MaxAsync(ri => (int?)ri.DisplayOrder) ?? -1;

        var hasCover = await _context.RoomImages
            .AnyAsync(ri => ri.RoomId == roomId && ri.IsCover);

        var mediaToAdd = new List<RoomImage>();
        var skipped = new List<string>();
        int uploadCount = 0;

        foreach (var file in files)
        {
            bool isVideo = _fileService.IsValidVideo(file.FileName, file.FileSize);
            bool isImage = _fileService.IsValidImage(file.FileName, file.FileSize);

            if (!isVideo && !isImage)
            {
                skipped.Add(file.FileName);
                continue;
            }

            string fileName, filePath;
            long fileSize;
            try
            {
                (fileName, filePath, fileSize) = await _fileService.UploadImageAsync(file.Stream, file.FileName, $"rooms/{roomId}");
            }
            catch (ArgumentException)
            {
                // İçerik uzantıya uymuyor (ör. .jpg adlı metin) ya da akış sınırı aştı; dosya diske bırakılmaz.
                skipped.Add(file.FileName);
                continue;
            }

            maxOrder++;
            var media = new RoomImage
            {
                RoomId = roomId,
                FileName = fileName,
                FilePath = filePath,
                DisplayOrder = maxOrder,
                IsCover = !isVideo && !hasCover && uploadCount == 0,
                FileSize = fileSize,
                IsVideo = isVideo
            };

            mediaToAdd.Add(media);
            uploadCount++;
        }

        var skippedText = skipped.Count == 0 ? null
            : $"Yüklenmeyen dosyalar (görsel/video değil, desteklenmeyen tür veya çok büyük): {string.Join(", ", skipped)}. " +
              "JPG, PNG, WEBP en çok 10 MB; MP4, MOV, WEBM en çok 80 MB olmalıdır.";
        if (!mediaToAdd.Any())
            return (false, skippedText ?? "Geçerli dosya bulunamadı. (JPG, PNG, WEBP — max 10MB | MP4, MOV, WEBM — max 80MB)", 0);

        var coverImage = mediaToAdd.FirstOrDefault(i => i.IsCover);
        if (coverImage != null)
            room.ImageUrl = coverImage.FilePath;

        await _context.RoomImages.AddRangeAsync(mediaToAdd);
        await _context.SaveChangesAsync();

        return (true, skippedText, mediaToAdd.Count);
    }

    public async Task<(bool Success, string? Error)> DeleteImageAsync(int imageId)
    {
        var image = await _context.RoomImages
            .Include(ri => ri.Room)
            .FirstOrDefaultAsync(ri => ri.Id == imageId);

        if (image == null)
            return (false, "Fotoğraf bulunamadı.");

        // Dosyayı sil
        _fileService.DeleteImage(image.FilePath);

        bool wasCover = image.IsCover;
        int roomId = image.RoomId;

        _context.RoomImages.Remove(image);
        await _context.SaveChangesAsync();

        // Kapak silindiyse sonraki fotoğrafı kapak yap
        if (wasCover)
        {
            var nextImage = await _context.RoomImages
                .Where(ri => ri.RoomId == roomId)
                .OrderBy(ri => ri.DisplayOrder)
                .FirstOrDefaultAsync();

            if (nextImage != null)
            {
                nextImage.IsCover = true;
                image.Room.ImageUrl = nextImage.FilePath;
            }
            else
            {
                image.Room.ImageUrl = null;
            }
            await _context.SaveChangesAsync();
        }

        return (true, null);
    }

    public async Task<(bool Success, string? Error)> SetCoverAsync(int imageId)
    {
        var image = await _context.RoomImages
            .Include(ri => ri.Room)
            .FirstOrDefaultAsync(ri => ri.Id == imageId);

        if (image == null)
            return (false, "Fotoğraf bulunamadı.");

        // Mevcut kapağı kaldır
        var currentCovers = await _context.RoomImages
            .Where(ri => ri.RoomId == image.RoomId && ri.IsCover)
            .ToListAsync();

        foreach (var cover in currentCovers)
            cover.IsCover = false;

        image.IsCover = true;
        image.Room.ImageUrl = image.FilePath;

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> ReorderImagesAsync(int roomId, List<int> imageIds)
    {
        var images = await _context.RoomImages
            .Where(ri => ri.RoomId == roomId)
            .ToListAsync();

        for (int i = 0; i < imageIds.Count; i++)
        {
            var img = images.FirstOrDefault(x => x.Id == imageIds[i]);
            if (img != null)
                img.DisplayOrder = i;
        }

        await _context.SaveChangesAsync();
        return (true, null);
    }

    public async Task<(bool Success, string? Error)> UpdateAltTextAsync(int imageId, string? altText)
    {
        var image = await _context.RoomImages.FindAsync(imageId);
        if (image == null)
            return (false, "Fotoğraf bulunamadı.");

        image.AltText = altText?.Trim();
        await _context.SaveChangesAsync();
        return (true, null);
    }
}