namespace IVA.HotelManagement.Web.Services;

/// <summary>Physical storage independent of a replaceable publish directory.</summary>
public sealed record PersistentStoragePaths(string UploadsPath, string DataProtectionKeysPath)
{
    public static PersistentStoragePaths Resolve(IConfiguration configuration, IWebHostEnvironment environment, bool createDirectories = true)
    {
        var uploads = ResolvePath(configuration["Storage:UploadsPath"],
            Path.Combine(environment.WebRootPath, "uploads"), environment.ContentRootPath);
        var keys = ResolvePath(configuration["Storage:DataProtectionKeysPath"],
            Path.Combine(environment.ContentRootPath, "App_Data", "DataProtection-Keys"), environment.ContentRootPath);
        if (Contains(uploads, keys) || Contains(keys, uploads))
            throw new InvalidOperationException("Medya ve DataProtection anahtar dizinleri çakışamaz.");
        AssertNoReparseAncestors(uploads);
        AssertNoReparseAncestors(keys);
        if (createDirectories)
        {
            Directory.CreateDirectory(uploads);
            Directory.CreateDirectory(keys);
        }
        AssertNoReparseAncestors(uploads);
        AssertNoReparseAncestors(keys);
        return new(uploads, keys);
    }

    private static string ResolvePath(string? configured, string fallback, string contentRoot)
    {
        if (string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(fallback);
        if (!Path.IsPathFullyQualified(configured))
            throw new InvalidOperationException("Kalıcı depolama yolları mutlak olmalıdır.");
        var path = Path.GetFullPath(configured);
        var publish = Path.GetFullPath(contentRoot);
        var physicalPublish = ResolveExistingLinks(publish);
        if (Contains(path, publish) || Contains(publish, path)
            || Contains(path, physicalPublish) || Contains(physicalPublish, path))
            throw new InvalidOperationException("Yapılandırılmış kalıcı depolama yolu yayın dizininin dışında olmalıdır.");
        return path;
    }

    private static string ResolveExistingLinks(string path)
    {
        var current = Path.GetPathRoot(path)!;
        foreach (var segment in path[current.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var info = new DirectoryInfo(current);
            try
            {
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    current = info.ResolveLinkTarget(true)?.FullName
                        ?? throw new InvalidOperationException($"Yayın dizini bağlantısı çözümlenemedi: {current}");
            }
            catch (DirectoryNotFoundException) { }
        }
        return Path.GetFullPath(current);
    }

    private static bool Contains(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative == "." || !Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static bool IsLink(string path) => (File.Exists(path) || Directory.Exists(path))
        && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static void AssertNoReparseAncestors(string path)
    {
        var current = Path.GetPathRoot(path)!;
        foreach (var segment in path[current.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException($"Kalıcı depolama yolu symlink/reparse point içeremez: {current}");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}
