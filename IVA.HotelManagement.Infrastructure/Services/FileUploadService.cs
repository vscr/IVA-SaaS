using IVA.HotelManagement.Core.Interfaces;

using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Infrastructure.Services;

public class FileUploadService : IFileUploadService
{
    private readonly string _uploadsRootPath;
    private readonly ITenantContext _tenant;
    private readonly TenantResourceNames _names;
    private readonly bool _allowLegacyDeletion;
    private readonly string[] _allowedImageExtensions = { ".jpg", ".jpeg", ".png", ".webp" };
    private readonly string[] _allowedVideoExtensions = { ".mp4", ".mov", ".webm" };
    public const long MaxImageSize = 10 * 1024 * 1024;  // 10 MB
    // One upload request stays under the 80 MB batch / 90 MB nginx / 100 MB Cloudflare limits (UploadLimits).
    public const long MaxVideoSize = 80 * 1024 * 1024;

    public FileUploadService(string webRootPath, ITenantContext tenant, bool allowLegacyDeletion = false,
        string? uploadsRootPath = null)
    {
        _uploadsRootPath = Path.GetFullPath(uploadsRootPath ?? Path.Combine(webRootPath, "uploads"));
        _tenant = tenant;
        _names = new TenantResourceNames(tenant);
        _allowLegacyDeletion = allowLegacyDeletion;
    }

    public async Task<(string FileName, string FilePath, long FileSize)> UploadImageAsync(
        Stream fileStream, string originalFileName, string subFolder)
    {
        var extension = Path.GetExtension(originalFileName).ToLowerInvariant();
        if (!_allowedImageExtensions.Contains(extension) && !_allowedVideoExtensions.Contains(extension))
            throw new ArgumentException("Desteklenmeyen medya uzantısı.", nameof(originalFileName));
        var uniqueName = $"{Guid.NewGuid():N}{extension}";
        var relativePath = $"/uploads/{_names.StorageKey([.. subFolder.Split('/'), uniqueName])}";
        var fullPath = ResolvePath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        var created = false;
        try
        {
            await using var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write);
            created = true;
            var maximum = _allowedVideoExtensions.Contains(extension) ? MaxVideoSize : MaxImageSize;
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await fileStream.ReadAsync(buffer)) != 0)
            {
                total += read;
                if (total > maximum) throw new ArgumentException("Dosya boyutu sınırı aşıldı.", nameof(fileStream));
                await stream.WriteAsync(buffer.AsMemory(0, read));
            }
        }
        catch
        {
            if (created) File.Delete(fullPath);
            throw;
        }

        if (!HasMediaContent(fullPath, _allowedVideoExtensions.Contains(extension)))
        {
            File.Delete(fullPath);
            throw new ArgumentException(InvalidContent);
        }

        var fileInfo = new FileInfo(fullPath);

        return (uniqueName, relativePath, fileInfo.Length);
    }

    public bool DeleteImage(string filePath)
    {
        if (string.IsNullOrEmpty(filePath)) return false;

        var tenantId = _tenant.Tenant.Id;
        var prefix = $"/uploads/tenants/{tenantId:N}/";
        var legacy = _allowLegacyDeletion && tenantId == SingleTenantCompatibility.TenantId
            && filePath.StartsWith("/uploads/", StringComparison.Ordinal)
            && !filePath.StartsWith("/uploads/tenants/", StringComparison.OrdinalIgnoreCase);
        if (!filePath.StartsWith(prefix, StringComparison.Ordinal) && !legacy) return false;

        string fullPath;
        try { fullPath = ResolvePath(filePath); }
        catch (ArgumentException) { return false; }
        catch (UnauthorizedAccessException) { return false; }

        return new ImageVariantService(_uploadsRootPath).DeleteSourceAndVariants(fullPath, tenantId);
    }

    private string ResolvePath(string url)
    {
        var segments = url.TrimStart('/').Split('/');
        if (segments.Length < 2 || !string.Equals(segments[0], "uploads", StringComparison.Ordinal))
            throw new ArgumentException("Geçersiz medya yolu.", nameof(url));
        // Reject traversal, backslashes, drive letters, alternate streams and URL escapes.
        _names.StorageKey(segments);
        if (segments.Any(s => s.EndsWith('.'))) throw new ArgumentException("Geçersiz dosya yolu.");
        var current = _uploadsRootPath;
        RejectLink(current);
        foreach (var segment in segments.Skip(1))
        {
            current = Path.Combine(current, segment);
            RejectLink(current);
        }
        return current;
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path))
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Bağlantılı dosya veya klasöre erişilemez.");
    }

    public const string InvalidContent = "Dosyanın içeriği geçerli bir görsel veya video değil.";

    /// <summary>The message an upload form shows for a rejected file.</summary>
    public static string RejectionMessage(ArgumentException error) =>
        error.Message == InvalidContent ? InvalidContent : "Geçersiz dosya. JPG, PNG veya WEBP; dosya başına en fazla 10 MB.";

    // The content decides, not the name: the header must be a known image (or video) signature and an image must
    // decode. A real image saved under another image extension is accepted; a renamed text file is not.
    // Internal: the IvaPms importer (Migration/IvaPms) applies the same rule to staged files.
    internal static bool HasMediaContent(string path, bool video)
    {
        var head = new byte[12];
        int length;
        using (var file = File.OpenRead(path)) length = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var span = head.AsSpan(0, length);
        if (video)
            return span.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3])
                || length >= 8 && QuickTimeBoxes.Contains(System.Text.Encoding.ASCII.GetString(span[4..8]));
        var image = span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
            || span.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])
            || length == 12 && span[..4].SequenceEqual("RIFF"u8) && span[8..].SequenceEqual("WEBP"u8);
        if (!image) return false;
        try { return new ImageMagick.MagickImageInfo(path).Width > 0; }
        catch (ImageMagick.MagickException) { return false; }
    }

    private static readonly HashSet<string> QuickTimeBoxes = ["ftyp", "moov", "mdat", "wide", "free", "skip", "pnot"];

    public bool IsValidImage(string fileName, long fileSize)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (fileSize > MaxImageSize) return false;

        var ext = Path.GetExtension(fileName).ToLower();
        return _allowedImageExtensions.Contains(ext);
    }

    public bool IsValidVideo(string fileName, long fileSize)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        if (fileSize > MaxVideoSize) return false;

        var ext = Path.GetExtension(fileName).ToLower();
        return _allowedVideoExtensions.Contains(ext);
    }
}
