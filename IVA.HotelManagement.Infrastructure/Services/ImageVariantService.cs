using System.Security.Cryptography;
using System.Text;
using ImageMagick;

namespace IVA.HotelManagement.Infrastructure.Services;

public sealed record ImageVariantResult(string PhysicalPath, string ContentType);

/// <summary>Creates bounded, tenant-scoped WebP derivatives of uploaded photos.</summary>
public sealed class ImageVariantService
{
    private const string Version = "magick-webp75-v1";
    private const long MaxSourceBytes = 10 * 1024 * 1024;
    private const long MaxPixels = 40_000_000;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".avif" };
    // Bounded striped gates coordinate rendering and deletion across service instances.
    // A source always uses the same gate; hash collisions only serialize unrelated sources.
    private static readonly SemaphoreSlim[] SourceGates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly string _uploadsRoot;
    private readonly string _cacheRoot;

    public ImageVariantService(string uploadsRoot)
    {
        _uploadsRoot = Path.GetFullPath(uploadsRoot);
        _cacheRoot = Path.Combine(_uploadsRoot, ".variants");
    }

    public async Task<ImageVariantResult?> GetOrCreateAsync(
        string sourcePath, Guid tenantId, bool multiTenant, int width, int? height,
        CancellationToken cancellationToken = default)
    {
        if (width is < 64 or > 2400 || height is < 64 or > 1800) return null;
        var sourceFile = ResolveSource(sourcePath, tenantId, multiTenant);
        if (sourceFile is null) return null;
        var sourceKey = SourceKey(sourceFile, tenantId);
        var gate = SourceGates[Convert.ToByte(sourceKey[..2], 16)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(sourceFile)) return null;
            var file = new FileInfo(sourceFile);
            if (file.Length is <= 0 or > MaxSourceBytes || !MatchesImageHeader(sourceFile)) return null;
            var keySource = $"{Version}|{tenantId:N}|{sourceFile}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{width}|{height}";
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keySource))).ToLowerInvariant();
            var directory = SourceDirectory(sourceKey);
            var output = Path.Combine(directory, key + ".webp");
            RejectCacheLinks(directory);
            if (IsLink(output)) return null;
            if (File.Exists(output)) return new(output, "image/webp");
            using var image = new MagickImage();
            image.Ping(sourceFile);
            if ((long)image.Width * image.Height > MaxPixels) return null;
            image.Read(sourceFile);
            image.AutoOrient();
            image.Strip();
            if (height.HasValue)
            {
                var scale = Math.Max(width / (double)image.Width, height.Value / (double)image.Height);
                image.Resize((uint)Math.Ceiling(image.Width * scale), (uint)Math.Ceiling(image.Height * scale));
                image.Crop((uint)width, (uint)height.Value, Gravity.Center);
            }
            else if (image.Width > width)
            {
                image.Resize((uint)width, 0);
            }

            image.Quality = 75;
            Directory.CreateDirectory(directory);
            var temporary = Path.Combine(directory, key + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await image.WriteAsync(stream, MagickFormat.WebP, cancellationToken);
                File.Move(temporary, output);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            return new(output, "image/webp");
        }
        catch (Exception ex) when (ex is MagickException or FileNotFoundException
            or DirectoryNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    // Caller must first authorize and validate the original path (FileUploadService.ResolvePath).
    internal bool DeleteSourceAndVariants(string sourceFile, Guid tenantId)
    {
        var sourceKey = SourceKey(sourceFile, tenantId);
        var gate = SourceGates[Convert.ToByte(sourceKey[..2], 16)];
        gate.Wait();
        try
        {
            var directory = SourceDirectory(sourceKey);
            RejectCacheLinks(directory);
            if (Directory.Exists(directory))
            {
                // Only this exact source directory, never a tenant-wide/global recursive purge.
                var files = Directory.GetFiles(directory);
                if (files.Any(IsLink)) throw new UnauthorizedAccessException("Bağlantılı varyant dosyasına erişilemez.");
                foreach (var cached in files.Where(p => Path.GetExtension(p) is ".webp" or ".tmp"))
                    File.Delete(cached);
                if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
            }
            var existed = File.Exists(sourceFile);
            if (existed) File.Delete(sourceFile);
            return existed;
        }
        finally { gate.Release(); }
    }

    // Counts the files a whole-hotel purge would remove (originals only; variants are cache).
    public int CountTenantFiles(Guid tenantId) => TenantFiles(tenantId).Count;

    // Whole-hotel purge used only by Demo hotel deletion, after the database deletion has committed:
    // every original under uploads/tenants/{id:N} with its cached variants, then the hotel folder itself.
    // A link anywhere in the tree aborts before anything is deleted; links are never followed.
    public int PurgeTenant(Guid tenantId)
    {
        var files = TenantFiles(tenantId);
        foreach (var file in files) DeleteSourceAndVariants(file, tenantId);
        var root = TenantRoot(tenantId);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        return files.Count;
    }

    private string TenantRoot(Guid tenantId) => Path.Combine(_uploadsRoot, "tenants", tenantId.ToString("N"));

    private List<string> TenantFiles(Guid tenantId)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("Otel kimliği gerekli.", nameof(tenantId));
        var root = TenantRoot(tenantId);
        foreach (var path in new[] { _uploadsRoot, Path.Combine(_uploadsRoot, "tenants"), root })
            if (IsLink(path)) throw new UnauthorizedAccessException("Bağlantılı otel klasörü silinemez.");
        var files = new List<string>();
        if (!Directory.Exists(root)) return files;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (IsLink(entry)) throw new UnauthorizedAccessException("Bağlantılı otel dosyası silinemez.");
                if (Directory.Exists(entry)) pending.Push(entry);
                else files.Add(entry);
            }
        }
        return files;
    }

    private static string SourceKey(string sourceFile, Guid tenantId)
    {
        var canonical = Path.GetFullPath(sourceFile);
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tenantId:N}|{canonical}"))).ToLowerInvariant();
    }

    private string SourceDirectory(string sourceKey) => Path.Combine(_cacheRoot, sourceKey[..2], sourceKey);

    private void RejectCacheLinks(string directory)
    {
        foreach (var path in new[] { _uploadsRoot, _cacheRoot, Path.GetDirectoryName(directory)!, directory })
            if (IsLink(path)) throw new UnauthorizedAccessException("Bağlantılı varyant klasörüne erişilemez.");
    }

    private string? ResolveSource(string? sourcePath, Guid tenantId, bool multiTenant)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || sourcePath.Length > 512 ||
            !sourcePath.StartsWith("/uploads/", StringComparison.Ordinal)) return null;
        var segments = sourcePath.Split('/');
        if (segments.Length < 4 || segments[0].Length != 0 ||
            segments.Skip(1).Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') ||
                s.IndexOfAny(['\\', ':', '%', '?', '#', '\0']) >= 0) ||
            !Extensions.Contains(Path.GetExtension(segments[^1]))) return null;
        if (segments[2].Equals("tenants", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length < 6 || !Guid.TryParseExact(segments[3], "N", out var requested) || requested != tenantId)
                return null;
        }
        else if (multiTenant) return null;

        try
        {
            var current = _uploadsRoot;
            if (IsLink(current)) return null;
            foreach (var segment in segments.Skip(2))
            {
                current = Path.Combine(current, segment);
                if (IsLink(current)) return null;
            }
            var full = Path.GetFullPath(current);
            var relative = Path.GetRelativePath(_uploadsRoot, full);
            return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(relative) ? null : full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsLink(string path) =>
        (File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool MatchesImageHeader(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < header.Length) return false;
        stream.ReadExactly(header);
        // Legacy uploads may have a .jpg name but contain WebP or AVIF bytes.
        // Decode only these known signatures regardless of the historical file name.
        return header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff
            || header[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            || header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8)
            || header[4..8].SequenceEqual("ftyp"u8) &&
                (header[8..12].SequenceEqual("avif"u8) || header[8..12].SequenceEqual("avis"u8));
    }
}
